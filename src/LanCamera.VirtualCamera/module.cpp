// LanCamera virtual camera: DLL entry points, class factory, registration.
// Copyright (c) 2026 KotorinChunChun. MIT License.
#include "activate.h"
#include "lancamera_vcam_ids.h"
#include "vcam_logon.h"
#include <cstdarg>
#include <cstdio>
#include <cwchar>

#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mfuuid.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "user32.lib")

static HMODULE g_module = nullptr;
static const CLSID kSourceClsid = LCM_VCAM_SOURCE_CLSID_INIT;

namespace lcmvcam {

static std::atomic<long> g_refs{0};
void ModuleAddRef() { g_refs.fetch_add(1); }
void ModuleRelease() { g_refs.fetch_sub(1); }
long ModuleRefCount() { return g_refs.load(); }

static std::mutex g_channel_mutex;
static std::wstring g_channel = LCM_VCAM_CHANNEL;

std::wstring CurrentChannel() {
    std::lock_guard<std::mutex> lock(g_channel_mutex);
    return g_channel;
}

void Trace(const wchar_t* fmt, ...) {
    wchar_t buf[512];
    int n = swprintf_s(buf, L"LanCamera.VCam[%lu]: ", GetCurrentProcessId());
    if (n < 0) n = 0;
    va_list ap;
    va_start(ap, fmt);
    _vsnwprintf_s(buf + n, ARRAYSIZE(buf) - static_cast<size_t>(n) - 2, _TRUNCATE, fmt, ap);
    va_end(ap);
    wcscat_s(buf, L"\n");
    OutputDebugStringW(buf);
}

// ---------------------------------------------------------------------------
// Activate
// ---------------------------------------------------------------------------
HRESULT Activate::RuntimeClassInitialize() { return MFCreateAttributes(&attrs_, 4); }

IFACEMETHODIMP Activate::ActivateObject(REFIID riid, void** ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    std::lock_guard<std::mutex> lock(mutex_);
    if (!source_) {
        ComPtr<MediaSource> s;
        auto channel = CurrentChannel();
        if (channel == LCM_VCAM_CHANNEL) {
            wchar_t logon[48]{};
            if (FAILED(attrs_->GetString(lcvcam::kLogonAttribute, logon, ARRAYSIZE(logon), nullptr)) ||
                !lcvcam::IsLogonSid(logon)) return E_ACCESSDENIED;
            channel = std::wstring(lcvcam::kPrefix) + logon;
        }
        const HRESULT hr = wrl::MakeAndInitialize<MediaSource>(&s, channel);
        if (FAILED(hr)) {
            Trace(L"media source creation failed 0x%08X", static_cast<unsigned>(hr));
            return hr;
        }
        source_ = s;
    }
    return source_->QueryInterface(riid, ppv);
}

IFACEMETHODIMP Activate::ShutdownObject() {
    ComPtr<MediaSource> s;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        s = std::move(source_);
    }
    if (s) s->Shutdown();
    return S_OK;
}

IFACEMETHODIMP Activate::DetachObject() {
    std::lock_guard<std::mutex> lock(mutex_);
    source_.Reset();
    return S_OK;
}

// ---------------------------------------------------------------------------
// Class factory
// ---------------------------------------------------------------------------
class ClassFactory final : public wrl::RuntimeClass<wrl::RuntimeClassFlags<wrl::ClassicCom>, IClassFactory>,
                           private ModuleObject {
public:
    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        ComPtr<Activate> a;
        HRESULT hr = wrl::MakeAndInitialize<Activate>(&a);
        if (FAILED(hr)) return hr;
        hr = a->QueryInterface(riid, ppv);
        if (hr == E_NOINTERFACE) hr = a->ActivateObject(riid, ppv); // e.g. IID_IMFMediaSource directly
        return hr;
    }
    IFACEMETHODIMP LockServer(BOOL lock) override {
        if (lock) ModuleAddRef();
        else ModuleRelease();
        return S_OK;
    }
};

// ---------------------------------------------------------------------------
// Registration
// ---------------------------------------------------------------------------
static HRESULT SetStringValue(HKEY key, const wchar_t* name, const wchar_t* value) {
    const DWORD bytes = static_cast<DWORD>((wcslen(value) + 1) * sizeof(wchar_t));
    return HRESULT_FROM_WIN32(RegSetValueExW(key, name, 0, REG_SZ, reinterpret_cast<const BYTE*>(value), bytes));
}

static HRESULT WriteServerKeys(HKEY root, const wchar_t* classes) {
    wchar_t path[MAX_PATH];
    wchar_t module[MAX_PATH];
    const DWORD n = GetModuleFileNameW(g_module, module, ARRAYSIZE(module));
    if (n == 0 || n >= ARRAYSIZE(module)) return HRESULT_FROM_WIN32(ERROR_FILENAME_EXCED_RANGE);
    swprintf_s(path, L"%s\\CLSID\\%s", classes, LCM_VCAM_SOURCE_CLSID_STRING);
    HKEY clsid_key = nullptr;
    LSTATUS st = RegCreateKeyExW(root, path, 0, nullptr, REG_OPTION_NON_VOLATILE, KEY_WRITE | KEY_WOW64_64KEY, nullptr, &clsid_key, nullptr);
    if (st != ERROR_SUCCESS) return HRESULT_FROM_WIN32(st);
    HRESULT hr = SetStringValue(clsid_key, nullptr, L"LanCamera Virtual Camera Media Source");
    HKEY inproc = nullptr;
    if (SUCCEEDED(hr)) {
        st = RegCreateKeyExW(clsid_key, L"InprocServer32", 0, nullptr, REG_OPTION_NON_VOLATILE, KEY_WRITE | KEY_WOW64_64KEY, nullptr, &inproc, nullptr);
        hr = HRESULT_FROM_WIN32(st);
    }
    if (SUCCEEDED(hr)) hr = SetStringValue(inproc, nullptr, module);
    if (SUCCEEDED(hr)) hr = SetStringValue(inproc, L"ThreadingModel", L"Both");
    if (inproc) RegCloseKey(inproc);
    RegCloseKey(clsid_key);
    if (FAILED(hr)) {
        RegDeleteTreeW(root, path);
    }
    return hr;
}

static HRESULT DeleteServerKeys(HKEY root, const wchar_t* classes) {
    wchar_t path[MAX_PATH];
    swprintf_s(path, L"%s\\CLSID\\%s", classes, LCM_VCAM_SOURCE_CLSID_STRING);
    HKEY parent = nullptr;
    wchar_t clsid_root[MAX_PATH];
    swprintf_s(clsid_root, L"%s\\CLSID", classes);
    LSTATUS st = RegOpenKeyExW(root, clsid_root, 0, KEY_READ | KEY_WRITE | DELETE | KEY_WOW64_64KEY, &parent);
    if (st == ERROR_FILE_NOT_FOUND) return S_OK;
    if (st != ERROR_SUCCESS) return HRESULT_FROM_WIN32(st);
    st = RegDeleteTreeW(parent, LCM_VCAM_SOURCE_CLSID_STRING);
    RegCloseKey(parent);
    if (st == ERROR_FILE_NOT_FOUND) return S_OK;
    return HRESULT_FROM_WIN32(st);
}

} // namespace lcmvcam

using namespace lcmvcam;

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        g_module = instance;
        DisableThreadLibraryCalls(instance);
    }
    return TRUE;
}

_Check_return_ STDAPI DllGetClassObject(_In_ REFCLSID rclsid, _In_ REFIID riid, _Outptr_ LPVOID FAR* ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (rclsid != kSourceClsid) return CLASS_E_CLASSNOTAVAILABLE;
    ComPtr<ClassFactory> f = wrl::Make<ClassFactory>();
    if (!f) return E_OUTOFMEMORY;
    return f->QueryInterface(riid, ppv);
}

__control_entrypoint(DllExport) STDAPI DllCanUnloadNow(void) { return ModuleRefCount() == 0 ? S_OK : S_FALSE; }

// Machine-wide registration (HKLM\SOFTWARE\Classes), the only one the Frame
// Server (LocalService) can see. Requires elevation; fails with
// E_ACCESSDENIED otherwise. Never falls back to HKCU, which would look
// registered to the user but be invisible to the Frame Server.
STDAPI DllRegisterServer(void) {
    const HRESULT hr = WriteServerKeys(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Classes");
    Trace(L"DllRegisterServer (HKLM) -> 0x%08X", static_cast<unsigned>(hr));
    return hr;
}

STDAPI DllUnregisterServer(void) {
    const HRESULT hr = DeleteServerKeys(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Classes");
    Trace(L"DllUnregisterServer (HKLM) -> 0x%08X", static_cast<unsigned>(hr));
    return hr;
}

// ---- test-only exports -----------------------------------------------------
STDAPI LcmVcamRegisterForCurrentUserTest(void) { return WriteServerKeys(HKEY_CURRENT_USER, L"Software\\Classes"); }

STDAPI LcmVcamUnregisterForCurrentUserTest(void) { return DeleteServerKeys(HKEY_CURRENT_USER, L"Software\\Classes"); }

STDAPI LcmVcamSetChannelForTest(const wchar_t* channel) {
    const wchar_t* c = channel ? channel : LCM_VCAM_CHANNEL;
    wchar_t probe[160];
    if (!lcvcam::BuildObjectName(c, false, L"Map", probe, ARRAYSIZE(probe))) return E_INVALIDARG;
    std::lock_guard<std::mutex> lock(g_channel_mutex);
    g_channel = c;
    return S_OK;
}
