// Test runner for LanCamera.VirtualCamera.dll (in-process). Copyright (c) 2026 KotorinChunChun. MIT License.
// Usage: LanCamera.VirtualCamera.Tests.exe [substring-filter] [--list]
#include "vcam_test_util.h"
#include <cstring>

void CheckPeerSamples();
int CompareTexture(bool writer);

namespace lcmtest {
std::vector<TestCase>& Registry() { static std::vector<TestCase> r; return r; }
static bool g_failed = false;
void ReportFailure(const char* file, int line, const char* expr, const char* detail) {
    g_failed = true;
    std::printf("    FAIL %s(%d): %s %s\n", file, line, expr, detail);
}
bool CurrentFailed() { return g_failed; }
} // namespace lcmtest

int main(int argc, char** argv) {
    SetConsoleOutputCP(CP_UTF8);
    const char* filter = nullptr;
    bool list = false, slow = false;
    for (int i = 1; i < argc; ++i) {
        if (!std::strcmp(argv[i], "--list")) list = true;
        else if (!std::strcmp(argv[i], "--slow")) slow = true;
        else filter = argv[i];
    }
    if (filter && !std::strcmp(filter, "--gpu-write")) return CompareTexture(true);
    if (filter && !std::strcmp(filter, "--gpu-read")) return CompareTexture(false);
    if (FAILED(CoInitializeEx(nullptr, COINIT_MULTITHREADED)) || FAILED(MFStartup(MF_VERSION, MFSTARTUP_LITE))) {
        std::printf("COM/MF init failed\n");
        return 2;
    }
    vt::Dll& dll = vt::GetDll();
    if (!dll.module || !dll.get_class_object) {
        std::printf("cannot load %ls (0x%08lX)\n", dll.path.c_str(), GetLastError());
        return 2;
    }
    if (filter && !std::strcmp(filter, "--peer")) {
        CheckPeerSamples();
        MFShutdown();
        CoUninitialize();
        return lcmtest::CurrentFailed() ? 1 : 0;
    }
    if (dll.unregister_hkcu) dll.unregister_hkcu(); // leftovers of an aborted run
    int passed = 0, failed = 0, skipped = 0;
    for (auto& t : lcmtest::Registry()) {
        if (filter && !std::strstr(t.name, filter)) continue;
        if (list) { std::printf("%s\n", t.name); continue; }
        if (std::strstr(t.name, "[slow]") && !slow) { ++skipped; continue; }
        std::printf("[ RUN  ] %s\n", t.name);
        std::fflush(stdout);
        lcmtest::g_failed = false;
        const ULONGLONG t0 = GetTickCount64();
        t.fn();
        const ULONGLONG ms = GetTickCount64() - t0;
        if (lcmtest::g_failed) { ++failed; std::printf("[ FAIL ] %s (%llu ms)\n", t.name, ms); }
        else { ++passed; std::printf("[  OK  ] %s (%llu ms)\n", t.name, ms); }
        std::fflush(stdout);
    }
    // The HKCU test registration must never survive the run.
    if (dll.unregister_hkcu) dll.unregister_hkcu();
    if (dll.set_channel) dll.set_channel(nullptr);
    MFShutdown();
    CoUninitialize();
    if (!list) std::printf("vcam tests: %d passed, %d failed, %d skipped\n", passed, failed, skipped);
    return failed == 0 ? 0 : 1;
}
