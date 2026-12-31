#ifndef POLYTERM_PTY_SHIM_H
#define POLYTERM_PTY_SHIM_H

#ifdef __cplusplus
extern "C" {
#endif

/*
 * Sets a PTY's kernel-recorded window size via ioctl(TIOCSWINSZ) - a fixed-arity C wrapper around
 * the real ioctl(2), which is variadic (int ioctl(int fd, unsigned long request, ...)). Apple
 * silicon passes variadic arguments on the stack only, unlike fixed ones, so a .NET P/Invoke of
 * ioctl itself reports success there without setting the size.
 *
 * Returns 0 on success, -errno on failure.
 */
int polyterm_pty_set_winsize(int fd, unsigned short rows, unsigned short cols);

#ifdef __cplusplus
}
#endif

#endif
