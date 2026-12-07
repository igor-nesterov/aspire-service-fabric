#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <process.h>

int main(void);

// Neither diagnostic uses CRT I/O, argv, environment setup or C++ constructors.
// Initialize MSVC's /GS cookie before entering any of the diagnostic's code.
__declspec(noreturn) void FabricLiftNativeStartup(void)
{
    __security_init_cookie();
    ExitProcess((UINT)main());
}
