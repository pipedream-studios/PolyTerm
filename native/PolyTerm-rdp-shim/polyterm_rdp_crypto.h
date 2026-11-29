/* OpenSSL setup FreeRDP needs, internal to the shim. */
#ifndef POLYTERM_RDP_CRYPTO_H
#define POLYTERM_RDP_CRYPTO_H

/* Has to run before FreeRDP first initialises OpenSSL, which is when it loads the legacy provider.
   Safe to call from any thread, any number of times. Does nothing outside Windows. */
void prdp_init_openssl(void);

#endif /* POLYTERM_RDP_CRYPTO_H */
