/*
 * PolyTerm RDP shim — a deliberately thin C ABI over FreeRDP 3's client API (issue #67).
 * Bind this, not FreeRDP's full API — insulates the C# side from upstream FreeRDP churn.
 * Scope: connect/display/input (first feature-ladder rung; see docs/polyterm-spec.md §5.2), plus
 * drive redirection (issue #269) and text clipboard sync (issue #389).
 */
#ifndef POLYTERM_RDP_SHIM_H
#define POLYTERM_RDP_SHIM_H

#include <stdint.h>

#ifdef __cplusplus
extern "C"
{
#endif

typedef struct prdp_handle prdp_handle;

/*
 * Fired once per completed frame that actually changed something (FreeRDP's own update->EndPaint,
 * skipped when its invalid region is empty). buffer points at the start of just the CHANGED
 * sub-rectangle (region_x, region_y, region_width, region_height) within FreeRDP's own GDI
 * backbuffer (RGBA32; stride is the *full frame's* row stride, not the region's - the region is a
 * view into the full buffer, not a tightly-packed copy, so respect stride when reading row-by-row).
 * full_width/full_height are the overall frame's dimensions, for sizing a persistent destination
 * buffer once - the region itself is normally much smaller, and even the first frame needn't cover
 * the whole desktop. The alpha byte doesn't mean anything: it's 0 for some of what a server draws
 * (all of xrdp's login screen, for one). Only valid for the duration of this callback, on one of
 * FreeRDP's own threads - copy it if you need it afterward; do not free it. Which thread depends on
 * how the server draws: the graphics pipeline's isn't the one other drawing arrives on. FreeRDP holds
 * its update lock around each frame, so two calls don't overlap.
 */
typedef void (*prdp_framebuffer_cb)(void* user_data, const uint8_t* buffer, int32_t full_width,
                                    int32_t full_height, int32_t region_x, int32_t region_y,
                                    int32_t region_width, int32_t region_height, int32_t stride);

/*
 * state: 1 = connected, 0 = disconnected (clean or after an error). When state is 0 and FreeRDP
 * recorded an error (either a failed connect or a post-connect disconnect, issue #380), message
 * describes what happened and error_code is freerdp_get_last_error's; otherwise both are NULL/0.
 * credentials_missing is 1 if FreeRDP asked for credentials during connect and there were none to
 * give (issue #410) - error_code can't say that itself, as it's then "connection cancelled", the
 * same as after prdp_disconnect.
 */
typedef void (*prdp_state_cb)(void* user_data, int32_t state, const char* message,
                              uint32_t error_code, int32_t credentials_missing);

/*
 * Fired when text is copied on the remote side. data is the remote clipboard's CF_UNICODETEXT,
 * exactly as it arrived: UTF-16LE, normally CRLF line endings and a terminating NUL, but none of that
 * is checked here - it's untrusted input from the server. length is in bytes. The server may announce
 * one copy more than once (Windows does), so the same text can arrive repeatedly. Only valid for the
 * duration of this callback, on one of FreeRDP's own threads - copy it if you need it afterward.
 */
typedef void (*prdp_clipboard_cb)(void* user_data, const uint8_t* data, int32_t length);

/*
 * One message from FreeRDP's or WinPR's log (issue #355). level is a WLOG_* value from
 * winpr/wlog.h: 0 TRACE, 1 DEBUG, 2 INFO, 3 WARN, 4 ERROR, 5 FATAL. tag is the logger's name, such as
 * "com.freerdp.core", function and line say where it was logged from, and message is the formatted
 * text, UTF-8 as far as FreeRDP makes it so. The strings are only valid for the duration of this
 * callback. It runs on whichever thread is logging, with FreeRDP's lock on the log held, so every
 * other thread that logs waits for it: it mustn't block, or call back into the shim.
 */
typedef void (*prdp_log_cb)(int32_t level, const char* tag, const char* function, int32_t line,
                            const char* message);

/*
 * Asks whether to trust a server's TLS certificate (issue #350). It's called for every certificate,
 * whatever FreeRDP or the OS would make of it: nothing has been checked, the name included. host and
 * port are the server being connected to. pem is length bytes of PEM text, the server's own
 * certificate first and then the chain it sent, which usually repeats that one - all of it untrusted
 * input from the server. Return 1 to trust it; anything else ends the connect. host and pem are only
 * valid for the duration of this callback. It runs on the connect's own thread, which waits for it, so
 * it can take as long as asking a person does (but see prdp_free, which waits for that thread too).
 */
typedef int32_t (*prdp_certificate_cb)(void* user_data, const char* host, int32_t port,
                                       const uint8_t* pem, int32_t length);

/*
 * Sends FreeRDP's and WinPR's log to on_log instead of stdout, for the whole process. level is the
 * lowest WLOG_* value to log (6 is off); messages below it are never formatted. A negative level
 * leaves FreeRDP's own setting, WLOG_LEVEL included. WLOG_FILTER applies either way. WLOG_APPENDER
 * does not: this replaces whatever it chose. Call once, before the first prdp_connect - replacing the
 * log's output while another thread is logging isn't safe. Returns 1 on success, 0 if not.
 */
int32_t prdp_set_log_callback(prdp_log_cb on_log, int32_t level);

/*
 * Connects asynchronously: spawns a background thread that runs FreeRDP's own connect + message
 * loop for the lifetime of the session. Returns NULL immediately on a same-thread setup failure
 * (bad arguments, out of memory); a later connection failure (auth, network, protocol) is reported
 * through on_state instead, since it only happens once the background thread starts running.
 *
 * drive_names/drive_paths (issue #269): drive_count parallel UTF-8 arrays of local folders to share
 * with the remote session, each one exactly what xfreerdp's `/drive:<name>,<path>` adds (an RDPDR
 * filesystem device; it shows up under "This PC" as "<name> on <client>"). drive_count 0 (both
 * arrays may then be NULL) leaves device redirection off. A path that doesn't exist is skipped with
 * a FreeRDP warning rather than failing the connect, matching xfreerdp.
 *
 * share_clipboard (issue #390): 0 leaves the clipboard channel unloaded, so nothing is shared in
 * either direction - on_clipboard never fires, prdp_set_clipboard_text sends nothing, and the remote
 * clipboard is left alone.
 *
 * keyboard_layout (issue #447): the Windows layout ID to announce, such as 0x0807 for Swiss German; 0
 * announces none. xrdp loads it when reconnecting to a session, and Windows when signing in to a new
 * one. It decides what the keys sent with prdp_send_key type.
 *
 * on_certificate decides whether the server is trusted; NULL trusts none. Only connections whose
 * certificate it can be asked about are made: legacy standard RDP security, which does without TLS and
 * so never gets that far, is turned off (issue #350).
 */
prdp_handle* prdp_connect(const char* host, int32_t port, const char* username,
                          const char* password, const char* domain, int32_t width, int32_t height,
                          const char* const* drive_names, const char* const* drive_paths,
                          int32_t drive_count, int32_t share_clipboard, uint32_t keyboard_layout,
                          prdp_framebuffer_cb on_framebuffer, prdp_state_cb on_state,
                          prdp_clipboard_cb on_clipboard, prdp_certificate_cb on_certificate,
                          void* user_data);

/*
 * Sets the text the remote side gets when it pastes, replacing whatever its clipboard held. data is
 * CF_UNICODETEXT bytes (UTF-16LE, CRLF line endings, terminating NUL included), copied before this
 * returns; NULL or a length of 0 means no text. Safe from any thread, and before the connection is up:
 * the latest value is announced as soon as the clipboard channel is ready.
 */
void prdp_set_clipboard_text(prdp_handle* handle, const uint8_t* data, int32_t length);

/* PTR_FLAGS_* from FreeRDP's own input.h (MOVE=0x0800, BUTTON1=0x1000, BUTTON2=0x2000, BUTTON3=0x4000, DOWN=0x8000). */
void prdp_send_mouse(prdp_handle* handle, uint16_t flags, int32_t x, int32_t y);

/* rdp_scancode: FreeRDP's own RDP_SCANCODE_* encoding (see freerdp/scancode.h) - a composite value,
 * low byte the raw PC/AT set-1 scancode, bit 0x100 set for "extended" keys (arrows, Insert/Delete/
 * Home/End/Page Up/Down, right Ctrl/Alt, etc.) - not just the raw byte alone. */
void prdp_send_key(prdp_handle* handle, int32_t down, uint32_t rdp_scancode);

/*
 * Sends a single Unicode code point directly via RDP's own Unicode keyboard input PDU, bypassing
 * scancodes (and therefore shift-state/keyboard-layout entirely) - the correct mechanism for typed
 * text, where the caller already knows the resulting character and has no physical-key/shift-state
 * information to send (unlike a real physical keypress). Only the Basic Multilingual Plane is
 * representable (a single UTF-16 code unit); anything beyond it is out of scope for this rung.
 */
void prdp_send_unicode_key(prdp_handle* handle, int32_t down, uint16_t unicode_code_point);

/*
 * Sends an RDP input synchronize event (KBD_SYNC_SCROLL_LOCK=0x01, KBD_SYNC_NUM_LOCK=0x02,
 * KBD_SYNC_CAPS_LOCK=0x04) to align the remote session's lock-key toggles with the local client.
 */
void prdp_sync_lock_keys(prdp_handle* handle, uint32_t flags);

/*
 * Requests disconnect; on_state(0, ...) fires once the background thread has actually stopped. One
 * sent just as a connect starts can be lost - prdp_free is what makes sure the thread stops.
 */
void prdp_disconnect(prdp_handle* handle);

/*
 * Stops the connection if it's still going, waits for the background thread, then releases all
 * resources. Callbacks can run until this returns. Never call it from one: it waits for the thread
 * they run on. A name lookup in progress can't be interrupted, so it can take as long as that does.
 */
void prdp_free(prdp_handle* handle);

/*
 * Returns 1 if FreeRDP can use MD4 and RC4, 0 if not. On Windows they come from OpenSSL's legacy
 * provider, legacy.dll next to the shim (issue #425). For tests and the packaging smoke test; the
 * app doesn't need to call it.
 */
int32_t prdp_legacy_crypto_available(void);

/*
 * Writes the runtime version of the loaded FreeRDP library (from freerdp_get_version, not the
 * build-time headers) into major, minor and revision (issue #811). Any pointer may be NULL.
 */
void prdp_freerdp_version(int32_t* major, int32_t* minor, int32_t* revision);

#ifdef __cplusplus
}
#endif

#endif /* POLYTERM_RDP_SHIM_H */
