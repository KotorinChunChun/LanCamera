// Virtual camera registration (MFCreateVirtualCamera). Copyright (c) 2026 KotorinChunChun. MIT License.
//
// Lifetime decisions:
//  * SESSION: the camera exists while the IMFVirtualCamera object is alive. close()
//    calls Stop() + Shutdown() and the camera disappears from Teams/Zoom.
//  * SYSTEM : the camera stays registered (and enabled) after close(): close() only
//    calls Shutdown() on our object, never Stop()/Remove(), so the Frame Server keeps
//    exposing it (showing "接続待ち" while the app is not running). It is removed only
//    by lcm_virtual_camera_remove_system().
// All IMFVirtualCamera calls run on a short-lived MTA worker thread, so callers on an
// STA (WPF UI thread) never own the object; the camera keeps the MTA alive with
// CoIncrementMTAUsage between calls.
#include "common.h"
#include "lancamera_vcam_ids.h"
#include "vcam_logon.h"
#include <mfapi.h>
#include <mfvirtualcamera.h>
#include <wrl/client.h>
#include <functional>
#include <new>
#include <thread>

#pragma comment(lib, "mfsensorgroup.lib")

using Microsoft::WRL::ComPtr;
using namespace lcm;

struct lcm_virtual_camera {
    ComPtr<IMFVirtualCamera> camera;
    int32_t lifetime = LCM_VCAM_LIFETIME_SESSION;
    CO_MTA_USAGE_COOKIE mta_cookie = nullptr;
    bool mf_started = false;
};

namespace {

// Runs fn on a fresh MTA thread and returns its HRESULT. The last-error message set
// on the worker thread is re-applied on the calling thread.
HRESULT RunInMta(const std::function<HRESULT(std::wstring& error)>& fn) {
    HRESULT result = E_UNEXPECTED;
    std::wstring error;
    try {
        std::thread t([&] {
            const HRESULT co = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            if (FAILED(co)) {
                result = co;
                error = L"CoInitializeEx failed";
                return;
            }
            result = fn(error);
            CoUninitialize();
        });
        t.join();
    } catch (...) {
        return Fail(E_OUTOFMEMORY, L"worker thread creation failed");
    }
    if (FAILED(result)) {
        SetLastErrorMessage(L"%s (0x%08X)", error.empty() ? L"virtual camera operation failed" : error.c_str(),
                            static_cast<unsigned>(result));
    }
    return result;
}

bool ValidName(const wchar_t* name) {
    if (!name) return false;
    const size_t n = wcsnlen(name, 129);
    return n > 0 && n <= 128;
}

} // namespace

LCM_API int32_t LCM_CALL lcm_virtual_camera_source_registered(void) {
    wchar_t key[160];
    swprintf_s(key, L"SOFTWARE\\Classes\\CLSID\\%s\\InprocServer32", LCM_VCAM_SOURCE_CLSID_STRING);
    HKEY h = nullptr;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, key, 0, KEY_READ | KEY_WOW64_64KEY, &h) != ERROR_SUCCESS) return 0;
    wchar_t raw[MAX_PATH * 2] = {};
    DWORD type = 0;
    DWORD bytes = sizeof(raw) - sizeof(wchar_t);
    const LSTATUS st = RegQueryValueExW(h, nullptr, nullptr, &type, reinterpret_cast<BYTE*>(raw), &bytes);
    RegCloseKey(h);
    if (st != ERROR_SUCCESS || (type != REG_SZ && type != REG_EXPAND_SZ) || bytes < sizeof(wchar_t)) return 0;
    raw[ARRAYSIZE(raw) - 1] = L'\0';
    wchar_t path[MAX_PATH * 2] = {};
    if (type == REG_EXPAND_SZ) {
        const DWORD n = ExpandEnvironmentStringsW(raw, path, ARRAYSIZE(path));
        if (n == 0 || n > ARRAYSIZE(path)) return 0;
    } else {
        wcscpy_s(path, raw);
    }
    const DWORD attr = GetFileAttributesW(path);
    return (attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_DIRECTORY)) ? 1 : 0;
}

LCM_API lcm_result LCM_CALL lcm_virtual_camera_create(const wchar_t* friendly_name, int32_t lifetime, int32_t access,
                                                     lcm_virtual_camera** out_camera) {
    if (!out_camera) return E_POINTER;
    *out_camera = nullptr;
    ClearLastErrorMessage();
    if (!ValidName(friendly_name)) return Fail(E_INVALIDARG, L"仮想カメラ名が不正です");
    if (lifetime != LCM_VCAM_LIFETIME_SESSION && lifetime != LCM_VCAM_LIFETIME_SYSTEM) return Fail(E_INVALIDARG, L"lifetime が不正です");
    if (access != LCM_VCAM_ACCESS_CURRENT_USER && access != LCM_VCAM_ACCESS_ALL_USERS) return Fail(E_INVALIDARG, L"access が不正です");
    if (!lcm_virtual_camera_source_registered()) {
        return Fail(REGDB_E_CLASSNOTREG,
                    L"仮想カメラの Media Source (LanCamera.VirtualCamera.dll) がコンピューター全体に登録されていません。"
                    L"管理者として tools\\Register-VirtualCamera.ps1 を実行するか、インストーラーで導入してください");
    }
    auto* cam = new (std::nothrow) lcm_virtual_camera();
    if (!cam) return Fail(E_OUTOFMEMORY, L"out of memory");
    cam->lifetime = lifetime;
    HRESULT hr = CoIncrementMTAUsage(&cam->mta_cookie);
    if (FAILED(hr)) {
        delete cam;
        return Fail(hr, L"CoIncrementMTAUsage failed");
    }
    hr = RunInMta([&](std::wstring& error) -> HRESULT {
        HRESULT r = MFStartup(MF_VERSION, MFSTARTUP_LITE);
        if (FAILED(r)) {
            error = L"MFStartup failed";
            return r;
        }
        cam->mf_started = true;
        BOOL supported = FALSE;
        r = MFIsVirtualCameraTypeSupported(MFVirtualCameraType_SoftwareCameraSource, &supported);
        if (FAILED(r) || !supported) {
            error = L"この Windows は仮想カメラ (MFCreateVirtualCamera) に対応していません (Windows 11 が必要)";
            return FAILED(r) ? r : HRESULT_FROM_WIN32(ERROR_NOT_SUPPORTED);
        }
        r = MFCreateVirtualCamera(MFVirtualCameraType_SoftwareCameraSource,
                                  lifetime == LCM_VCAM_LIFETIME_SYSTEM ? MFVirtualCameraLifetime_System : MFVirtualCameraLifetime_Session,
                                  access == LCM_VCAM_ACCESS_ALL_USERS ? MFVirtualCameraAccess_AllUsers : MFVirtualCameraAccess_CurrentUser,
                                  friendly_name, LCM_VCAM_SOURCE_CLSID_STRING, nullptr, 0, &cam->camera);
        if (FAILED(r)) {
            error = (r == E_ACCESSDENIED || r == HRESULT_FROM_WIN32(ERROR_ACCESS_DENIED))
                        ? L"仮想カメラの作成が拒否されました (全ユーザー向けは管理者権限が必要)"
                        : L"MFCreateVirtualCamera に失敗しました";
            return r;
        }
        wchar_t logon[48]{};
        r = lcvcam::GetLogon(logon);
        if (SUCCEEDED(r)) r = cam->camera->SetString(lcvcam::kLogonAttribute, logon);
        if (FAILED(r)) {
            error = L"仮想出力のログオンセッションを識別できません";
            cam->camera->Shutdown();
            cam->camera.Reset();
            return r;
        }
        r = cam->camera->Start(nullptr); // synchronous
        if (FAILED(r)) {
            error = L"仮想カメラの開始 (IMFVirtualCamera::Start) に失敗しました。Windows Camera Frame Server サービスを確認してください";
            cam->camera->Shutdown();
            cam->camera.Reset();
            return r;
        }
        return S_OK;
    });
    if (FAILED(hr)) {
        if (cam->mf_started) {
            RunInMta([](std::wstring&) { return MFShutdown(); });
        }
        CoDecrementMTAUsage(cam->mta_cookie);
        delete cam;
        return hr;
    }
    *out_camera = cam;
    return S_OK;
}

LCM_API void LCM_CALL lcm_virtual_camera_close(lcm_virtual_camera* camera) {
    if (!camera) return;
    RunInMta([camera](std::wstring&) -> HRESULT {
        if (camera->camera) {
            if (camera->lifetime == LCM_VCAM_LIFETIME_SESSION) camera->camera->Stop();
            camera->camera->Shutdown();
            camera->camera.Reset();
        }
        if (camera->mf_started) MFShutdown();
        return S_OK;
    });
    if (camera->mta_cookie) CoDecrementMTAUsage(camera->mta_cookie);
    delete camera;
}

LCM_API lcm_result LCM_CALL lcm_virtual_camera_remove_system(const wchar_t* friendly_name, int32_t access) {
    ClearLastErrorMessage();
    if (!ValidName(friendly_name)) return Fail(E_INVALIDARG, L"仮想カメラ名が不正です");
    if (access != LCM_VCAM_ACCESS_CURRENT_USER && access != LCM_VCAM_ACCESS_ALL_USERS) return Fail(E_INVALIDARG, L"access が不正です");
    return RunInMta([&](std::wstring& error) -> HRESULT {
        HRESULT r = MFStartup(MF_VERSION, MFSTARTUP_LITE);
        if (FAILED(r)) {
            error = L"MFStartup failed";
            return r;
        }
        ComPtr<IMFVirtualCamera> cam;
        r = MFCreateVirtualCamera(MFVirtualCameraType_SoftwareCameraSource, MFVirtualCameraLifetime_System,
                                  access == LCM_VCAM_ACCESS_ALL_USERS ? MFVirtualCameraAccess_AllUsers : MFVirtualCameraAccess_CurrentUser,
                                  friendly_name, LCM_VCAM_SOURCE_CLSID_STRING, nullptr, 0, &cam);
        if (SUCCEEDED(r)) {
            r = cam->Remove();
            if (FAILED(r)) error = L"仮想カメラの削除 (IMFVirtualCamera::Remove) に失敗しました";
            cam->Shutdown();
        } else {
            error = L"MFCreateVirtualCamera に失敗しました";
        }
        MFShutdown();
        return r;
    });
}
