/* Hands FreeRDP's and WinPR's log (WLog) to the embedding application. See polyterm_rdp_shim.h. */

/* winsock2.h before windows.h, as in polyterm_rdp_shim.c. */
#ifdef _WIN32
#include <winsock2.h>
#endif

#include "polyterm_rdp_shim.h"

#include <winpr/wlog.h>

/* Set before the appender that reads it is in place, and not changed after. */
static prdp_log_cb prdp_on_log;

static BOOL prdp_log_message(const wLogMessage* message)
{
	/* PrefixString is the logger's name: the prefix format set below is nothing else, and there's no
	   other way to get it from here. */
	prdp_on_log((int32_t)message->Level, message->PrefixString, message->FunctionName,
	            (int32_t)message->LineNumber, message->TextString);
	return TRUE;
}

int32_t prdp_set_log_callback(prdp_log_cb on_log, int32_t level)
{
	if (on_log == NULL)
		return 0;

	/* Every other logger writes through the root's appender unless given its own, which nothing in
	   this process does. */
	wLog* root = WLog_GetRoot();
	if (root == NULL || !WLog_SetLogAppenderType(root, WLOG_APPENDER_CALLBACK))
		return 0;

	prdp_on_log = on_log;
	wLogCallbacks callbacks = { 0 };
	callbacks.message = prdp_log_message;

	wLogAppender* appender = WLog_GetLogAppender(root);
	if (appender == NULL || !WLog_ConfigureAppender(appender, "callbacks", &callbacks) ||
	    !WLog_Layout_SetPrefixFormat(root, WLog_GetLogLayout(root), "%mn"))
	{
		/* Back to the console: a callback appender with no callback would lose everything. There's
		   nothing more to do if that fails too. */
		const BOOL restored = WLog_SetLogAppenderType(root, WLOG_APPENDER_CONSOLE);
		(void)restored;
		return 0;
	}

	if (level >= 0 && !WLog_SetLogLevel(root, (DWORD)level))
		return 0;

	return 1;
}
