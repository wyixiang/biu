#include <stdint.h>

// fd remains the caller's responsibility. The engine creates its own descriptor.
int32_t BiuCoreStart(const char *home, const char *configuration, int32_t fd);
void BiuCoreStop(void);
