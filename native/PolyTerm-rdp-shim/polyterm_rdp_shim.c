/* PolyTerm RDP shim implementation. See polyterm_rdp_shim.h for the ABI contract. */

/* winsock2.h must be included before windows.h ends up pulled in transitively (via the FreeRDP/WinPR
   headers below) - the classic winsock.h-vs-winsock2.h ordering pitfall - so this comes first, ahead
   of everything else in the file. */
#ifdef _WIN32
#include <winsock2.h>
#endif

#include "polyterm_rdp_shim.h"
#include "polyterm_rdp_clipboard.h"
#include "polyterm_rdp_crypto.h"

#include <inttypes.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include <freerdp/freerdp.h>
#include <freerdp/channels/rdpgfx.h>
#include <freerdp/client.h>
#include <freerdp/client/cmdline.h>
#include <freerdp/client/rdpgfx.h>
#include <freerdp/error.h>
#include <freerdp/event.h>
#include <freerdp/gdi/gdi.h>
#include <freerdp/gdi/gfx.h>
#include <freerdp/input.h>
#include <freerdp/settings.h>

typedef struct
{
	rdpClientContext common; /* must be first member - FreeRDP casts between rdpContext*, rdpClientContext* and our type */

	prdp_framebuffer_cb on_framebuffer;
	prdp_state_cb on_state;
	prdp_certificate_cb on_certificate;
	void* user_data;

	/* WinPR's own CreateThread/WaitForSingleObject, not pthread directly - WinPR already provides
	   these as genuine cross-platform primitives (a thin wrapper on Windows, a pthread-based
	   emulation on Linux/macOS), so this one thread stays a single code path on every platform
	   instead of needing an #ifdef _WIN32 branch and a separate Windows pthread port. */
	HANDLE thread;
	int thread_started;

	/* Set by prdp_authenticate on the connect thread, which is also the only one to read it. */
	int32_t credentials_missing;

	prdp_clipboard clipboard;
} prdpContext;

struct prdp_handle
{
	rdpContext* context;
};

/* Resets the accumulated invalid region at the start of each new frame, matching the exact pattern
   FreeRDP's own reference sample client uses (client/Sample/tf_freerdp.c's tf_begin_paint) - without
   this the region in prdp_end_paint below would just keep growing across frames instead of
   reflecting only what changed since the last one. */
static BOOL prdp_begin_paint(rdpContext* context)
{
	rdpGdi* gdi = context->gdi;
	if (gdi != NULL && gdi->primary != NULL && gdi->primary->hdc != NULL &&
	    gdi->primary->hdc->hwnd != NULL && gdi->primary->hdc->hwnd->invalid != NULL)
	{
		gdi->primary->hdc->hwnd->invalid->null = TRUE;
	}
	return TRUE;
}

static BOOL prdp_end_paint(rdpContext* context)
{
	prdpContext* ctx = (prdpContext*)context;
	rdpGdi* gdi = context->gdi;

	if (gdi == NULL || ctx->on_framebuffer == NULL)
		return TRUE;

	HGDI_WND hwnd = (gdi->primary != NULL && gdi->primary->hdc != NULL) ? gdi->primary->hdc->hwnd : NULL;
	if (hwnd == NULL || hwnd->invalid == NULL || hwnd->invalid->null)
		return TRUE; /* nothing actually changed this frame - matches the reference client's own check */

	/* FreeRDP's own accumulated bounding rect of everything that changed since the last
	   prdp_begin_paint - individual sub-rects (hwnd->cinvalid/ninvalid) exist too, but a single
	   bounding rect keeps this shim's ABI simple, and real UI changes are usually already close to
	   one contiguous area (a window, a menu, a line of text) rather than scattered pixels. */
	int32_t x = hwnd->invalid->x;
	int32_t y = hwnd->invalid->y;
	int32_t w = hwnd->invalid->w;
	int32_t h = hwnd->invalid->h;

	/* Defensive clamp to the real buffer bounds - shouldn't ever be needed given FreeRDP's own
	   invalidation only ever covers the desktop it itself owns, but a malformed/out-of-range region
	   here would otherwise read past the end of primary_buffer. */
	if (x < 0) { w += x; x = 0; }
	if (y < 0) { h += y; y = 0; }
	if (x + w > gdi->width) w = gdi->width - x;
	if (y + h > gdi->height) h = gdi->height - y;
	if (w <= 0 || h <= 0)
		return TRUE;

	const uint8_t* region_start = gdi->primary_buffer + (size_t)y * gdi->stride + (size_t)x * 4;
	ctx->on_framebuffer(ctx->user_data, region_start, gdi->width, gdi->height, x, y, w, h,
	                    (int32_t)gdi->stride);
	return TRUE;
}

/* With FreeRDP_ExternalCertificateManagement on, this is the only check a certificate gets, and
   FreeRDP's own (its certificate store, and the OS's) never run (issue #350). A positive return
   accepts it and 0 ends the connect; a negative one would too, logging the whole certificate. */
static int prdp_verify_x509_certificate(freerdp* instance, const BYTE* data, size_t length,
                                        const char* hostname, UINT16 port, DWORD flags)
{
	(void)flags;
	prdpContext* ctx = (prdpContext*)instance->context;
	if (ctx->on_certificate == NULL || data == NULL || length > INT32_MAX)
		return 0;
	return ctx->on_certificate(ctx->user_data, hostname, port, data, (int32_t)length) == 1 ? 1 : 0;
}

/* Neither of these two runs while FreeRDP_ExternalCertificateManagement is on. 0 rejects the
   certificate. */
static DWORD prdp_verify_certificate(freerdp* instance, const char* host, UINT16 port,
                                      const char* common_name, const char* subject,
                                      const char* issuer, const char* fingerprint, DWORD flags)
{
	(void)instance;
	(void)host;
	(void)port;
	(void)common_name;
	(void)subject;
	(void)issuer;
	(void)fingerprint;
	(void)flags;
	return 0;
}

/* freerdp_client_context_new installs FreeRDP's command-line client callbacks, several of which
   prompt on stdin/stdout. Nobody can answer inside an app, so the connect would hang (issue #409).
   prdp_client_new replaces each of those with one of the functions below, which never read from
   anywhere. VerifyCertificateEx above is another; LogonErrorInfo and RetryDialog only log, so
   FreeRDP's own stay. */

/* TLS and standard RDP security call this on every connect, filled-in credentials included, and
   FALSE cancels the connect. As FreeRDP's own callback does there, carry on with whatever there is,
   empty strings too: that's how xrdp gets to show its login screen. Every other reason means
   credentials are needed and there's nowhere to get them (NLA with a blank username, say).
   Returning FALSE records that, for on_state to pass on. */
static BOOL prdp_authenticate(freerdp* instance, char** username, char** password, char** domain,
                              rdp_auth_reason reason)
{
	(void)domain;
	if ((reason == AUTH_TLS || reason == AUTH_RDP) && *username != NULL && *password != NULL)
		return TRUE;
	((prdpContext*)instance->context)->credentials_missing = 1;
	return FALSE;
}

static BOOL prdp_choose_smartcard(freerdp* instance, SmartcardCertInfo** cert_list, DWORD count,
                                  DWORD* choice, BOOL gateway)
{
	(void)instance;
	(void)cert_list;
	(void)count;
	(void)choice;
	(void)gateway;
	return FALSE;
}

static DWORD prdp_verify_changed_certificate(freerdp* instance, const char* host, UINT16 port,
                                             const char* common_name, const char* subject,
                                             const char* issuer, const char* fingerprint,
                                             const char* old_subject, const char* old_issuer,
                                             const char* old_fingerprint, DWORD flags)
{
	(void)instance;
	(void)host;
	(void)port;
	(void)common_name;
	(void)subject;
	(void)issuer;
	(void)fingerprint;
	(void)old_subject;
	(void)old_issuer;
	(void)old_fingerprint;
	(void)flags;
	return 0;
}

/* An RD Gateway's message. One that needs consent can't be agreed to for the user. */
static BOOL prdp_present_gateway_message(freerdp* instance, UINT32 type, BOOL isDisplayMandatory,
                                         BOOL isConsentMandatory, size_t length,
                                         const WCHAR* message)
{
	(void)instance;
	(void)type;
	(void)isDisplayMandatory;
	(void)length;
	(void)message;
	return !isConsentMandatory;
}

/* Entra ID sign-in, which would ask for a URL to be pasted back in. */
static BOOL prdp_get_access_token(freerdp* instance, AccessTokenType tokenType, char** token,
                                  size_t count, ...)
{
	(void)instance;
	(void)tokenType;
	(void)token;
	(void)count;
	return FALSE;
}

/* FreeRDP loads the cliprdr channel when FreeRDP_RedirectClipboard is on (prdp_connect sets it
   from share_clipboard), and the rdpgfx one when FreeRDP_SupportGraphicsPipeline is. These hand each
   to its handler once it's up, and take it away again before it's torn down - for rdpgfx, FreeRDP's
   GDI layer, which draws it into the same buffer and ends each frame through prdp_end_paint. A server
   that doesn't use the graphics pipeline never opens that one. */
static void prdp_on_channel_connected(void* context, const ChannelConnectedEventArgs* e)
{
	if (strcmp(e->name, CLIPRDR_SVC_CHANNEL_NAME) == 0)
		prdp_clipboard_attach(&((prdpContext*)context)->clipboard,
		                      (CliprdrClientContext*)e->pInterface);
	else if (strcmp(e->name, RDPGFX_DVC_CHANNEL_NAME) == 0)
		(void)gdi_graphics_pipeline_init(((rdpContext*)context)->gdi,
		                                 (RdpgfxClientContext*)e->pInterface);
}

static void prdp_on_channel_disconnected(void* context, const ChannelDisconnectedEventArgs* e)
{
	if (strcmp(e->name, CLIPRDR_SVC_CHANNEL_NAME) == 0)
		prdp_clipboard_detach(&((prdpContext*)context)->clipboard);
	else if (strcmp(e->name, RDPGFX_DVC_CHANNEL_NAME) == 0)
		gdi_graphics_pipeline_uninit(((rdpContext*)context)->gdi,
		                             (RdpgfxClientContext*)e->pInterface);
}

/* The server changed the desktop's size, with FreeRDP_DesktopWidth/Height already updated to match.
   The graphics pipeline calls this whenever the server resets its graphics, and FreeRDP asserts that
   it's set. The next frame passes the new size on. */
static BOOL prdp_desktop_resize(rdpContext* context)
{
	return gdi_resize(context->gdi,
	                  freerdp_settings_get_uint32(context->settings, FreeRDP_DesktopWidth),
	                  freerdp_settings_get_uint32(context->settings, FreeRDP_DesktopHeight));
}

static BOOL prdp_pre_connect(freerdp* instance)
{
	rdpContext* context = instance->context;
	if (PubSub_SubscribeChannelConnected(context->pubSub, prdp_on_channel_connected) < 0 ||
	    PubSub_SubscribeChannelDisconnected(context->pubSub, prdp_on_channel_disconnected) < 0)
		return FALSE;
	return freerdp_settings_set_uint32(context->settings, FreeRDP_ColorDepth, 32);
}

static BOOL prdp_post_connect(freerdp* instance)
{
	/* RGBA32 (not BGRA32) specifically so this matches IFramebufferChannel.Format's Rgba32
	   contract byte-for-byte on the C# side, same convention VncFramebufferChannel already uses -
	   letting FreeRDP's own GDI layer do this conversion means the C# side needs zero per-pixel
	   byte-swapping. */
	if (!gdi_init(instance, PIXEL_FORMAT_RGBA32))
		return FALSE;

	instance->context->update->BeginPaint = prdp_begin_paint;
	instance->context->update->EndPaint = prdp_end_paint;
	instance->context->update->DesktopResize = prdp_desktop_resize;
	return TRUE;
}

static void prdp_post_disconnect(freerdp* instance)
{
	if (instance->context->gdi != NULL)
	{
		gdi_free(instance);
	}
}

static BOOL prdp_client_new(freerdp* instance, rdpContext* context)
{
	(void)instance;
	prdpContext* ctx = (prdpContext*)context;
	ctx->on_framebuffer = NULL;
	ctx->on_state = NULL;
	ctx->on_certificate = NULL;
	ctx->user_data = NULL;
	ctx->thread_started = 0;
	ctx->credentials_missing = 0;
	prdp_clipboard_init(&ctx->clipboard);
	instance->PreConnect = prdp_pre_connect;
	instance->PostConnect = prdp_post_connect;
	instance->PostDisconnect = prdp_post_disconnect;
	instance->VerifyCertificateEx = prdp_verify_certificate;
	instance->VerifyChangedCertificateEx = prdp_verify_changed_certificate;
	/* Not deprecated, whatever the compiler says: in older FreeRDP headers (3.26.0, but not 3.34.0), the
	   mark meant for the field before it, VerifyChangedCertificate, lands on this one. Linux builds use
	   the distribution's FreeRDP, which can be older than the one vcpkg gives Windows and macOS. */
	WINPR_PRAGMA_DIAG_PUSH
	WINPR_PRAGMA_DIAG_IGNORED_DEPRECATED_DECL
	instance->VerifyX509Certificate = prdp_verify_x509_certificate;
	WINPR_PRAGMA_DIAG_POP
	instance->AuthenticateEx = prdp_authenticate;
	instance->ChooseSmartcard = prdp_choose_smartcard;
	instance->PresentGatewayMessage = prdp_present_gateway_message;
	instance->GetAccessToken = prdp_get_access_token;
	return TRUE;
}

static void prdp_client_free(freerdp* instance, rdpContext* context)
{
	(void)instance;
	prdp_clipboard_uninit(&((prdpContext*)context)->clipboard);
}

/* Same as xfreerdp's `/drive:<name>,<path>`, once per share: freerdp_client_add_device_channel
   turns on FreeRDP_DeviceRedirection (so the default LoadChannels, freerdp_client_load_channels,
   loads the rdpdr static channel) and adds an RDPDR_DTYP_FILESYSTEM device, sanitizing the name
   and skipping (with a WLog warning) a path that doesn't exist. Going through this public cmdline
   helper rather than freerdp_device_new directly keeps that validation in FreeRDP's hands. The
   rdpdr and drive channels are compiled into libfreerdp-client itself (BUILTIN_CHANNELS), on
   every build this shim links: vcpkg's static osx/dynamic windows builds and Ubuntu's freerdp3. */
static BOOL prdp_add_drives(rdpSettings* settings, const char* const* names,
                            const char* const* paths, int32_t count)
{
	for (int32_t i = 0; i < count; i++)
	{
		if (paths[i] == NULL || paths[i][0] == '\0')
			continue;
		/* An empty name lets FreeRDP derive one from the path (its name_from_path). */
		const char* name = (names[i] != NULL && names[i][0] != '\0') ? names[i] : NULL;
		const char* params[3] = { "drive", paths[i], NULL };
		size_t param_count = 2;
		if (name != NULL)
		{
			params[1] = name;
			params[2] = paths[i];
			param_count = 3;
		}
		if (!freerdp_client_add_device_channel(settings, param_count, params))
			return FALSE;
	}
	return TRUE;
}

static DWORD prdp_thread_proc(LPVOID arg)
{
	rdpContext* context = (rdpContext*)arg;
	prdpContext* ctx = (prdpContext*)context;
	freerdp* instance = context->instance;

	BOOL connected = freerdp_connect(instance);
	if (ctx->on_state != NULL)
	{
		if (connected)
		{
			ctx->on_state(ctx->user_data, 1, NULL, 0, 0);
		}
		else
		{
			/* freerdp_get_last_error_string returns a literal from FreeRDP's own static string
			   table (not heap-allocated), so it's safe to reference straight into the snprintf
			   buffer without an extra copy/lifetime concern. Includes the raw code alongside the
			   string because the string table doesn't cover every possible code (falls back to
			   "Unknown error"), and the code alone is enough to look up in error.h even then. */
			UINT32 error_code = freerdp_get_last_error(context);
			char message[256];
			snprintf(message, sizeof(message), "freerdp_connect failed: %s (0x%08" PRIX32 ")",
			         freerdp_get_last_error_string(error_code), error_code);
			ctx->on_state(ctx->user_data, 0, message, error_code, ctx->credentials_missing);
		}
	}

	if (connected)
	{
		while (!freerdp_shall_disconnect_context(context))
		{
			HANDLE handles[64];
			DWORD count = freerdp_get_event_handles(context, handles, 64);
			if (count == 0)
				break;
			WaitForMultipleObjects(count, handles, FALSE, 100);
			if (!freerdp_check_event_handles(context))
				break;
		}
		/* Read the error before freerdp_disconnect so teardown can't clear or replace it (issue #380). */
		UINT32 error_code = freerdp_get_last_error(context);
		freerdp_disconnect(instance);

		if (ctx->on_state != NULL)
		{
			if (error_code != 0)
			{
				char message[512];
				snprintf(message, sizeof(message), "%s (0x%08" PRIX32 ")",
				         freerdp_get_last_error_string(error_code), error_code);
				ctx->on_state(ctx->user_data, 0, message, error_code, 0);
			}
			else
			{
				ctx->on_state(ctx->user_data, 0, NULL, 0, 0);
			}
		}
	}

	return 0;
}

prdp_handle* prdp_connect(const char* host, int32_t port, const char* username,
                          const char* password, const char* domain, int32_t width, int32_t height,
                          const char* const* drive_names, const char* const* drive_paths,
                          int32_t drive_count, int32_t share_clipboard, uint32_t keyboard_layout,
                          prdp_framebuffer_cb on_framebuffer, prdp_state_cb on_state,
                          prdp_clipboard_cb on_clipboard, prdp_certificate_cb on_certificate,
                          void* user_data)
{
	if (drive_count < 0 || (drive_count > 0 && (drive_names == NULL || drive_paths == NULL)))
		return NULL;

#ifdef _WIN32
	/* Unlike Linux/macOS (plain BSD sockets, no init step), Windows requires Winsock to be
	   initialized via WSAStartup before ANY socket call - including getaddrinfo - will work at all.
	   WinPR itself never calls this on Windows (confirmed: grepping the FreeRDP/WinPR source, the
	   only real call site is inside the reference wfreerdp.exe CLI client's own main(), not any
	   library code this shim links against) - it's entirely the embedding application's
	   responsibility. Without it, freerdp_connect fails immediately with
	   FREERDP_ERROR_DNS_NAME_NOT_FOUND even for a bare IP literal, before any real network I/O is
	   attempted - confirmed the hard way against a real Windows build. Safe to call once per
	   prdp_connect: per Microsoft's own docs, WSAStartup is reference-counted internally, so repeat
	   calls across multiple connects in this process's lifetime are expected and safe, paired 1:1
	   with the WSACleanup in prdp_free below. */
	WSADATA wsa_data;
	if (WSAStartup(MAKEWORD(2, 2), &wsa_data) != 0)
		return NULL;
#endif

	prdp_init_openssl();

	RDP_CLIENT_ENTRY_POINTS entry = { 0 };
	entry.Size = sizeof(RDP_CLIENT_ENTRY_POINTS);
	entry.Version = RDP_CLIENT_INTERFACE_VERSION;
	entry.ContextSize = sizeof(prdpContext);
	entry.ClientNew = prdp_client_new;
	entry.ClientFree = prdp_client_free;

	rdpContext* context = freerdp_client_context_new(&entry);
	if (context == NULL)
		goto fail;

	prdpContext* ctx = (prdpContext*)context;
	ctx->on_framebuffer = on_framebuffer;
	ctx->on_state = on_state;
	ctx->on_certificate = on_certificate;
	ctx->user_data = user_data;
	ctx->clipboard.on_text = on_clipboard;
	ctx->clipboard.user_data = user_data;

	rdpSettings* settings = context->settings;
	BOOL ok = freerdp_settings_set_string(settings, FreeRDP_ServerHostname, host) &&
	          freerdp_settings_set_uint32(settings, FreeRDP_ServerPort, (UINT32)port) &&
	          freerdp_settings_set_string(settings, FreeRDP_Username, username) &&
	          freerdp_settings_set_string(settings, FreeRDP_Password, password) &&
	          freerdp_settings_set_uint32(settings, FreeRDP_DesktopWidth, (UINT32)width) &&
	          freerdp_settings_set_uint32(settings, FreeRDP_DesktopHeight, (UINT32)height) &&
	          freerdp_settings_set_bool(settings, FreeRDP_AutoReconnectionEnabled, FALSE) &&
	          /* Every TLS certificate goes to prdp_verify_x509_certificate (issue #350). Without this,
	             FreeRDP accepts some on its own, such as one in its own certificate store. */
	          freerdp_settings_set_bool(settings, FreeRDP_ExternalCertificateManagement, TRUE) &&
	          /* Standard RDP security has no TLS, so no certificate ever reaches that function: left
	             on, a server (or whatever is posing as it) could pick it and skip the check. */
	          freerdp_settings_set_bool(settings, FreeRDP_RdpSecurity, FALSE) &&
	          freerdp_settings_set_bool(settings, FreeRDP_RedirectClipboard, share_clipboard != 0) &&
	          freerdp_settings_set_uint32(settings, FreeRDP_KeyboardLayout, keyboard_layout) &&
	          /* The graphics pipeline (issue #348), off in FreeRDP unless a client asks for it, as
	             xfreerdp does. Without it Windows 11 sends window movement very slowly, and some
	             servers, such as GNOME Remote Desktop, close the connection. The frame markers go
	             with it, as they do in FreeRDP's own client. */
	          freerdp_settings_set_bool(settings, FreeRDP_SupportGraphicsPipeline, TRUE) &&
	          freerdp_settings_set_bool(settings, FreeRDP_FrameMarkerCommandEnabled, TRUE) &&
	          /* NLA (CredSSP) is required by this server (confirmed: disabling it server-side
	             rejects with HYBRID_REQUIRED_BY_SERVER), so it stays on. But WinPR's SSPI Negotiate
	             layer tries Kerberos before NTLM and, on this Ubuntu-packaged FreeRDP build, a
	             Kerberos credential-acquisition failure ("Cannot find KDC for realm") aborts the
	             whole handshake instead of falling back to NTLM - confirmed independently of this
	             shim's own code, via the distro's own xfreerdp3 CLI failing identically against the
	             same real server/credential. Excluding kerberos from the offered package list (the
	             same fix as xfreerdp3's own `/auth-pkg-list:!kerberos` flag) skips straight to NTLM,
	             which then completes the full handshake correctly. Only relevant for non-domain/
	             workgroup targets - a real Kerberos realm wouldn't need this. */
	          freerdp_settings_set_string(settings, FreeRDP_AuthenticationPackageList, "!kerberos");

	if (domain != NULL && domain[0] != '\0')
		ok = ok && freerdp_settings_set_string(settings, FreeRDP_Domain, domain);

	if (ok && drive_count > 0)
		ok = prdp_add_drives(settings, drive_names, drive_paths, drive_count);

	prdp_handle* handle = ok ? (prdp_handle*)malloc(sizeof(prdp_handle)) : NULL;
	if (handle == NULL)
		goto fail;
	handle->context = context;

	ctx->thread = CreateThread(NULL, 0, prdp_thread_proc, context, 0, NULL);
	if (ctx->thread == NULL)
	{
		free(handle);
		goto fail;
	}
	ctx->thread_started = 1;

	return handle;

fail:
	if (context != NULL)
		freerdp_client_context_free(context);
#ifdef _WIN32
	/* There's no handle for prdp_free to match the WSAStartup above with. */
	WSACleanup();
#endif
	return NULL;
}

void prdp_send_mouse(prdp_handle* handle, uint16_t flags, int32_t x, int32_t y)
{
	if (handle == NULL || handle->context == NULL)
		return;
	freerdp_input_send_mouse_event(handle->context->input, flags, (UINT16)x, (UINT16)y);
}

void prdp_send_key(prdp_handle* handle, int32_t down, uint32_t rdp_scancode)
{
	if (handle == NULL || handle->context == NULL)
		return;
	freerdp_input_send_keyboard_event_ex(handle->context->input, down != 0, FALSE, rdp_scancode);
}

void prdp_send_unicode_key(prdp_handle* handle, int32_t down, uint16_t unicode_code_point)
{
	if (handle == NULL || handle->context == NULL)
		return;
	UINT16 flags = down ? 0 : KBD_FLAGS_RELEASE;
	freerdp_input_send_unicode_keyboard_event(handle->context->input, flags, unicode_code_point);
}

void prdp_sync_lock_keys(prdp_handle* handle, uint32_t flags)
{
	if (handle == NULL || handle->context == NULL)
		return;
	freerdp_input_send_synchronize_event(handle->context->input, flags);
}

void prdp_set_clipboard_text(prdp_handle* handle, const uint8_t* data, int32_t length)
{
	if (handle == NULL || handle->context == NULL)
		return;
	prdp_clipboard_set_text(&((prdpContext*)handle->context)->clipboard, data, length);
}

void prdp_disconnect(prdp_handle* handle)
{
	if (handle == NULL || handle->context == NULL)
		return;
	freerdp_abort_connect_context(handle->context);
}

void prdp_free(prdp_handle* handle)
{
	if (handle == NULL)
		return;
	if (handle->context != NULL)
	{
		prdpContext* ctx = (prdpContext*)handle->context;
		if (ctx->thread_started)
		{
			/* One abort isn't enough: freerdp_connect, and the retry it makes (freerdp_reconnect),
			   each reset it as they start, so one that comes just before is lost - and a server that
			   has gone silent would then be waited on for good (issue #411). Repeat it until the
			   thread has gone. */
			do
			{
				freerdp_abort_connect_context(handle->context);
			} while (WaitForSingleObject(ctx->thread, 100) == WAIT_TIMEOUT);
			CloseHandle(ctx->thread);
		}
		freerdp_client_context_free(handle->context);
	}
	free(handle);
#ifdef _WIN32
	/* Matches the WSAStartup in prdp_connect - only reached for a handle that made it past that
	   call (WSAStartup itself failing returns NULL before a handle is ever allocated), so this is
	   always 1:1 with a successful WSAStartup. */
	WSACleanup();
#endif
}

void prdp_freerdp_version(int32_t* major, int32_t* minor, int32_t* revision)
{
	int maj = 0;
	int min = 0;
	int rev = 0;
	freerdp_get_version(&maj, &min, &rev);
	if (major != NULL)
		*major = (int32_t)maj;
	if (minor != NULL)
		*minor = (int32_t)min;
	if (revision != NULL)
		*revision = (int32_t)rev;
}
