/* OpenSSL setup for FreeRDP. See polyterm_rdp_crypto.h. */

/* winsock2.h before windows.h, as in polyterm_rdp_shim.c. */
#ifdef _WIN32
#include <winsock2.h>
#include <windows.h>
#include <openssl/provider.h>
#endif

#include "polyterm_rdp_crypto.h"
#include "polyterm_rdp_shim.h"

#include <winpr/crypto.h>
#include <winpr/ssl.h>
#include <winpr/wlog.h>

#ifdef _WIN32

#define TAG "com.polyterm.rdp.crypto"
#define PRDP_PATH_CHARS 4096

/* OpenSSL hands module paths to LoadLibraryA, so they have to be in the process's ANSI code page,
   not UTF-8 (unless that is the code page). Fails rather than substitute characters. */
static BOOL prdp_to_ansi(const WCHAR* wide, char* ansi, int size)
{
	const BOOL utf8 = GetACP() == CP_UTF8;
	BOOL lossy = FALSE;
	const int written =
	    WideCharToMultiByte(CP_ACP, utf8 ? 0 : WC_NO_BEST_FIT_CHARS, wide, -1, ansi, size, NULL,
	                        utf8 ? NULL : &lossy);
	return written > 0 && !lossy;
}

static BOOL CALLBACK prdp_set_module_path(PINIT_ONCE once, PVOID param, PVOID* result)
{
	(void)once;
	(void)param;
	(void)result;

	/* The folder this DLL was loaded from: legacy.dll ships next to it (and to libcrypto). */
	HMODULE module = NULL;
	WCHAR folder[PRDP_PATH_CHARS];
	DWORD length = 0;
	if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
	                           GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
	                       (LPCWSTR)&prdp_set_module_path, &module))
		length = GetModuleFileNameW(module, folder, PRDP_PATH_CHARS);

	WCHAR* separator = (length > 0 && length < PRDP_PATH_CHARS) ? wcsrchr(folder, L'\\') : NULL;
	if (separator == NULL)
	{
		WLog_WARN(TAG, "Can't find the shim's own folder; OpenSSL's legacy provider may not load");
		return TRUE;
	}
	*separator = L'\0';

	char path[PRDP_PATH_CHARS];
	BOOL converted = prdp_to_ansi(folder, path, sizeof(path));
	if (!converted)
	{
		/* A folder name the code page can't hold usually still has an ASCII short (8.3) name. */
		WCHAR short_folder[PRDP_PATH_CHARS];
		const DWORD short_length = GetShortPathNameW(folder, short_folder, PRDP_PATH_CHARS);
		converted = short_length > 0 && short_length < PRDP_PATH_CHARS &&
		            prdp_to_ansi(short_folder, path, sizeof(path));
	}

	if (!converted || !OSSL_PROVIDER_set_default_search_path(NULL, path))
		WLog_WARN(TAG, "Can't point OpenSSL at the app's folder; its legacy provider may not load");

	return TRUE;
}

#endif /* _WIN32 */

void prdp_init_openssl(void)
{
#ifdef _WIN32
	/* vcpkg's OpenSSL looks for provider modules such as legacy.dll in a built-in folder
	   (C:\Program Files\OpenSSL\bin), not next to itself, so FreeRDP got no MD4 or RC4 (issue #425).
	   Set through the API rather than OPENSSL_MODULES: that variable would be inherited by every
	   process PolyTerm starts, local shells included. This also takes priority over the variable and
	   the built-in folder, so another OpenSSL install's modules are never loaded. */
	static INIT_ONCE once = INIT_ONCE_STATIC_INIT;
	InitOnceExecuteOnce(&once, prdp_set_module_path, NULL, NULL);
#endif
}

int32_t prdp_legacy_crypto_available(void)
{
	prdp_init_openssl();
	if (!winpr_InitializeSSL(WINPR_SSL_INIT_DEFAULT))
		return 0;

	BYTE digest[WINPR_MD4_DIGEST_LENGTH] = { 0 };
	if (!winpr_Digest(WINPR_MD_MD4, "", 0, digest, sizeof(digest)))
		return 0;

	const BYTE key[16] = { 0 };
	WINPR_RC4_CTX* rc4 = winpr_RC4_New(key, sizeof(key));
	if (rc4 == NULL)
		return 0;
	winpr_RC4_Free(rc4);
	return 1;
}
