// Direct3D 11 device selection for the compositor. Copyright (c) 2026 KotorinChunChun. MIT License.
#pragma once
#include <windows.h>
#include <d3d11_1.h>
#include <dxgi1_6.h>
#include <wrl/client.h>
#include <string>

namespace lcm::comp {

struct D3DDevice {
    Microsoft::WRL::ComPtr<ID3D11Device> device;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext> context;
    bool is_hardware = false;
    std::wstring adapter;
    D3D_FEATURE_LEVEL feature_level = D3D_FEATURE_LEVEL_11_0;
};

// True for adapters the compositor must not use as its "hardware" device:
// software adapters, Microsoft Basic Render Driver, Microsoft Remote Display Adapter
// (RDP indirect display) and any other Microsoft (VendorId 0x1414) adapter.
bool IsExcludedAdapter(const DXGI_ADAPTER_DESC1& desc);

// Creates a device on the best hardware adapter (high-performance preference order),
// falling back to WARP. force_warp skips the hardware adapters.
HRESULT CreateCompositorDevice(bool force_warp, D3DDevice& out);

// True when hr indicates the device was removed/reset and must be recreated.
bool IsDeviceLost(HRESULT hr);

// Reads an environment variable via the Win32 API (sees SetEnvironmentVariable from
// any module, unlike the CRT copy). Returns empty when not set.
std::wstring GetEnv(const wchar_t* name);

} // namespace lcm::comp
