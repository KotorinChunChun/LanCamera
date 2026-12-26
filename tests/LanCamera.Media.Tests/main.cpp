// Test runner. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "test_framework.h"
#include "lancamera_media.h"
#include <cstring>

namespace lcmtest {
std::vector<TestCase>& Registry() { static std::vector<TestCase> r; return r; }
static bool g_failed = false;
void ReportFailure(const char* file, int line, const char* expr, const char* detail) {
    g_failed = true;
    std::printf("    FAIL %s(%d): %s %s\n", file, line, expr, detail);
}
bool CurrentFailed() { return g_failed; }
} // namespace lcmtest

// Four independent groups of at most 45 seconds, so that the build can run them side by side.
static int GroupOf(const char* name) {
    if (std::strstr(name, "_sw")) return 1; // software codecs
    for (const char* s : {"codec.encoder_", "codec.latency_", "codec.create_time"}) if (std::strstr(name, s)) return 2;
    return std::strstr(name, "codec.") ? 3 : 4;
}

int main(int argc, char** argv) {
    SetConsoleOutputCP(CP_UTF8);
    const char* filter = nullptr;
    int group = 0;
    bool list = false, camera = false, slow = false;
    for (int i = 1; i < argc; ++i) {
        if (!std::strcmp(argv[i], "--list")) list = true;
        else if (!std::strcmp(argv[i], "--camera")) camera = true;
        else if (!std::strcmp(argv[i], "--slow")) slow = true;
        else if (!std::strcmp(argv[i], "--group") && i + 1 < argc) group = std::atoi(argv[++i]);
        else filter = argv[i];
    }
    if (FAILED(lcm_initialize(LCM_API_VERSION))) { std::printf("lcm_initialize failed\n"); return 2; }
    int passed = 0, failed = 0, skipped = 0;
    for (auto& t : lcmtest::Registry()) {
        if (filter && !std::strstr(t.name, filter)) continue;
        if (group && GroupOf(t.name) != group) continue;
        if (list) { std::printf("%s\n", t.name); continue; }
        if ((std::strstr(t.name, "[camera]") && !camera) || (std::strstr(t.name, "[slow]") && !slow)) { ++skipped; continue; }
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
    lcm_shutdown();
    if (!list) std::printf("native tests: %d passed, %d failed, %d skipped\n", passed, failed, skipped);
    return failed == 0 ? 0 : 1;
}
