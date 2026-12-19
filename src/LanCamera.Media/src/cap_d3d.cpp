// D3D11 helpers for capture / scaler. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "cap_d3d.h"
#include <d3d10.h>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace lcm::cap {

HRESULT CreateHardwareDevice(ComPtr<ID3D11Device>& device, ComPtr<ID3D11DeviceContext>& context, std::wstring* adapter_name) {
    device.Reset();
    context.Reset();
    ComPtr<IDXGIFactory1> factory;
    HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    if (FAILED(hr)) return hr;

    ComPtr<IDXGIAdapter1> best;
    DXGI_ADAPTER_DESC1 best_desc{};
    for (UINT i = 0;; ++i) {
        ComPtr<IDXGIAdapter1> a;
        if (factory->EnumAdapters1(i, &a) == DXGI_ERROR_NOT_FOUND) break;
        DXGI_ADAPTER_DESC1 d{};
        if (FAILED(a->GetDesc1(&d))) continue;
        if (d.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) continue;
        if (d.VendorId == 0x1414) continue; // Microsoft Basic Render / Remote Display Adapter
        if (!best || d.DedicatedVideoMemory > best_desc.DedicatedVideoMemory) {
            best = a;
            best_desc = d;
        }
    }
    if (!best) return DXGI_ERROR_NOT_FOUND;

    static const D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1};
    const UINT flags = D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    hr = D3D11CreateDevice(best.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, flags, levels, ARRAYSIZE(levels), D3D11_SDK_VERSION,
                           &device, nullptr, &context);
    if (FAILED(hr)) return hr;
    ComPtr<ID3D10Multithread> mt;
    if (SUCCEEDED(device.As(&mt))) mt->SetMultithreadProtected(TRUE);
    if (adapter_name) *adapter_name = best_desc.Description;
    return S_OK;
}

} // namespace lcm::cap
