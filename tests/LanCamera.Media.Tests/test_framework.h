// Minimal test framework for LanCamera native tests. Copyright (c) 2026 KotorinChunChun. MIT License.
// Usage:  LCM_TEST(name) { LCM_CHECK(cond); LCM_CHECK_HR(hr); }
// Run:    LanCamera.Media.Tests.exe [substring-filter] [--list] [--group 1|2|3|4]
// Tests tagged with "[camera]" in their name need a physical camera and are skipped
// unless --camera is passed. Tests tagged "[slow]" run only with --slow.
#pragma once
#include <windows.h>
#include <cstdio>
#include <functional>
#include <string>
#include <vector>

namespace lcmtest {
struct TestCase { const char* name; void (*fn)(); };
std::vector<TestCase>& Registry();
struct Registrar { Registrar(const char* n, void (*f)()) { Registry().push_back({n, f}); } };
void ReportFailure(const char* file, int line, const char* expr, const char* detail);
bool CurrentFailed();
} // namespace lcmtest

#define LCM_TEST_CONCAT2(a, b) a##b
#define LCM_TEST_CONCAT(a, b) LCM_TEST_CONCAT2(a, b)
#define LCM_TEST(name)                                                                   \
    static void LCM_TEST_CONCAT(lcm_test_fn_, __LINE__)();                               \
    static lcmtest::Registrar LCM_TEST_CONCAT(lcm_test_reg_, __LINE__)(name, &LCM_TEST_CONCAT(lcm_test_fn_, __LINE__)); \
    static void LCM_TEST_CONCAT(lcm_test_fn_, __LINE__)()

#define LCM_CHECK(cond) do { if (!(cond)) { lcmtest::ReportFailure(__FILE__, __LINE__, #cond, ""); return; } } while (0)
#define LCM_CHECK_MSG(cond, ...) do { if (!(cond)) { char _b[512]; snprintf(_b, sizeof(_b), __VA_ARGS__); lcmtest::ReportFailure(__FILE__, __LINE__, #cond, _b); return; } } while (0)
#define LCM_CHECK_HR(expr) do { HRESULT _hr = (expr); if (FAILED(_hr)) { char _b[64]; snprintf(_b, sizeof(_b), "hr=0x%08X", (unsigned)_hr); lcmtest::ReportFailure(__FILE__, __LINE__, #expr, _b); return; } } while (0)
// Prints a measurement line that tools can grep: "METRIC name=value unit"
#define LCM_METRIC(name, value, unit) std::printf("METRIC %s=%.3f %s\n", name, static_cast<double>(value), unit)
