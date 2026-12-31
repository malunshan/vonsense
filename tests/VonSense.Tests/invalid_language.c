#include <stdint.h>
#ifdef _WIN32
__declspec(dllexport)
#else
__attribute__((visibility("default")))
#endif
const uint32_t *tree_sitter_invalid(void) {
    static const uint32_t unsupported_abi = 16;
    return &unsupported_abi;
}
