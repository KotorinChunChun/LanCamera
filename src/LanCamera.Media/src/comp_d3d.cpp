// Direct3D 11 device selection for the compositor. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "comp_d3d.h"
#include <cwchar>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace lcm::comp {

namespace {
constexpr UINT kVendorMicrosoft = 0x1414;
const D3D_FEATURE_LEVEL kLevels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};

HRESULT CreateOn(IDXGIAdapter* adapter, D3D_DRIVER_TYPE type, D3DDevice& out) {
    const UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    ComPtr<ID3D11Device> dev;
    ComPtr<ID3D11DeviceContext> ctx;
    D3D_FEATURE_LEVEL fl{};
    HRESULT hr = D3D11CreateDevice(adapter, type, nullptr, flags, kLevels, ARRAYSIZE(kLevels), D3D11_SDK_VERSION, &dev, &fl, &ctx);
    if (hr == E_INVALIDARG) // runtimes without 11_1 support
        hr = D3D11CreateDevice(adapter, type, nullptr, flags, kLevels + 1, 1, D3D11_SDK_VERSION, &dev, &fl, &ctx);
    if (FAILED(hr)) return hr;
    out.device = dev;
    out.context = ctx;
    out.feature_level = fl;
    // Best effort: keep compositing responsive when other apps (meeting clients) load the GPU.
    ComPtr<IDXGIDevice> dxgi;
    if (SUCCEEDED(dev.As(&dxgi))) {
        if (FAILED(dxgi->SetGPUThreadPriority(7))) (void)dxgi->SetGPUThreadPriority(2);
    }
    return S_OK;
}
} // namespace

bool IsExcludedAdapter(const DXGI_ADAPTER_DESC1& desc) {
    if (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) return true;
    if (desc.VendorId == kVendorMicrosoft) return true;
    if (std::wcsstr(desc.Description, L"Remote Display") || std::wcsstr(desc.Description, L"Basic Render")) return true;
    return false;
}

std::wstring GetEnv(const wchar_t* name) {
    wchar_t buf[256];
    const DWORD n = GetEnvironmentVariableW(name, buf, ARRAYSIZE(buf));
    if (n == 0 || n >= ARRAYSIZE(buf)) return {};
    return std::wstring(buf, n);
}

HRESULT CreateCompositorDevice(bool force_warp, D3DDevice& out) {
    out = D3DDevice{};
    if (!force_warp) {
        ComPtr<IDXGIFactory1> factory;
        if (SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) {
            std::vector<ComPtr<IDXGIAdapter1>> adapters;
            ComPtr<IDXGIFactory6> f6;
            if (SUCCEEDED(factory.As(&f6))) {
                for (UINT i = 0;; ++i) {
                    ComPtr<IDXGIAdapter1> a;
                    if (FAILED(f6->EnumAdapterByGpuPreference(i, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, IID_PPV_ARGS(&a)))) break;
                    adapters.push_back(a);
                }
            } else {
                for (UINT i = 0;; ++i) {
                    ComPtr<IDXGIAdapter1> a;
                    if (FAILED(factory->EnumAdapters1(i, &a))) break;
                    adapters.push_back(a);
                }
            }
            for (auto& a : adapters) {
                DXGI_ADAPTER_DESC1 desc{};
                if (FAILED(a->GetDesc1(&desc)) || IsExcludedAdapter(desc)) continue;
                if (SUCCEEDED(CreateOn(a.Get(), D3D_DRIVER_TYPE_UNKNOWN, out))) {
                    out.is_hardware = true;
                    out.adapter = desc.Description;
                    return S_OK;
                }
            }
        }
    }
    const HRESULT hr = CreateOn(nullptr, D3D_DRIVER_TYPE_WARP, out);
    if (FAILED(hr)) return hr;
    out.is_hardware = false;
    out.adapter = L"Microsoft Basic Render Driver (WARP)";
    return S_OK;
}

bool IsDeviceLost(HRESULT hr) {
    return hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET || hr == DXGI_ERROR_DEVICE_HUNG ||
           hr == DXGI_ERROR_DRIVER_INTERNAL_ERROR;
}

} // namespace lcm::comp
