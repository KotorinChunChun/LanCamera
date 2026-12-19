// D3D11 device selection for the H.264 codecs. Copyright (c) 2026 KotorinChunChun. MIT License.
#pragma once
#include "common.h"
#include <d3d11.h>
#include <mfapi.h>
#include <mfidl.h>
#include <wrl/client.h>
#include <string>

namespace lcm::codec {

struct CodecD3D {
    Microsoft::WRL::ComPtr<ID3D11Device> device;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext> context;
    Microsoft::WRL::ComPtr<IMFDXGIDeviceManager> manager;
    UINT reset_token = 0;
    std::wstring adapter_name;
    UINT vendor_id = 0;
    LUID luid{};
};

// Creates a D3D11 device (VIDEO_SUPPORT, multithread protected) on a hardware
// adapter, preferring Intel and never using Microsoft Basic Render / Remote
// Display adapters, plus an IMFDXGIDeviceManager bound to it.
// Fails with DXGI_ERROR_NOT_FOUND when no suitable adapter exists.
HRESULT CreateCodecD3D(CodecD3D& out);

// Process-wide shared device + manager for all codec MFTs (saves ~30 ms per codec
// creation). Re-created when the cached device was removed. Thread-safe.
HRESULT GetSharedCodecD3D(CodecD3D& out);

} // namespace lcm::codec
