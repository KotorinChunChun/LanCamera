// D3D11 helpers for capture / scaler (hardware adapter selection). Copyright (c) 2026 KotorinChunChun. MIT License.
#pragma once
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <string>

namespace lcm::cap {

// Creates a D3D11 device with D3D11_CREATE_DEVICE_VIDEO_SUPPORT on the best hardware
// adapter: software adapters and Microsoft adapters (Basic Render, Remote Display,
// vendor 0x1414) are skipped; among the rest the one with most dedicated memory wins.
// The device is multithread-protected (required when shared with Media Foundation).
HRESULT CreateHardwareDevice(Microsoft::WRL::ComPtr<ID3D11Device>& device, Microsoft::WRL::ComPtr<ID3D11DeviceContext>& context,
                             std::wstring* adapter_name);

} // namespace lcm::cap
