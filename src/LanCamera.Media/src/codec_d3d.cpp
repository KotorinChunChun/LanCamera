// D3D11 device selection for the H.264 codecs. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "codec_d3d.h"
#include "codec_util.h"
#include <d3d11_4.h>
#include <dxgi1_2.h>
#include <algorithm>
#include <iterator>
#include <mutex>
#include <vector>

namespace lcm::codec {

using Microsoft::WRL::ComPtr;

namespace {
constexpr UINT kVendorMicrosoft = 0x1414;
constexpr UINT kVendorIntel = 0x8086;
} // namespace

HRESULT CreateCodecD3D(CodecD3D& out) {
    ComPtr<IDXGIFactory1> factory;
    HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    if (FAILED(hr)) return hr;

    struct Candidate { ComPtr<IDXGIAdapter1> adapter; DXGI_ADAPTER_DESC1 desc; int score; };
    std::vector<Candidate> candidates;
    for (UINT i = 0;; ++i) {
        ComPtr<IDXGIAdapter1> a;
        if (factory->EnumAdapters1(i, &a) == DXGI_ERROR_NOT_FOUND) break;
        DXGI_ADAPTER_DESC1 d{};
        if (FAILED(a->GetDesc1(&d))) continue;
        // Skip WARP / Basic Render / Remote Display (no video engine).
        if ((d.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) || d.VendorId == kVendorMicrosoft) continue;
        int score = d.VendorId == kVendorIntel ? 100 : 50;
        candidates.push_back({a, d, score});
    }
    std::stable_sort(candidates.begin(), candidates.end(), [](const Candidate& x, const Candidate& y) { return x.score > y.score; });

    static const D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1, D3D_FEATURE_LEVEL_10_0};
    for (auto& c : candidates) {
        ComPtr<ID3D11Device> dev;
        ComPtr<ID3D11DeviceContext> ctx;
        hr = D3D11CreateDevice(c.adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr,
            D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels,
            static_cast<UINT>(std::size(levels)), D3D11_SDK_VERSION, &dev, nullptr, &ctx);
        if (FAILED(hr)) {
            Trace(L"D3D11CreateDevice failed on %s (0x%08X)", c.desc.Description, static_cast<unsigned>(hr));
            continue;
        }
        ComPtr<ID3D11Multithread> mt;
        if (SUCCEEDED(dev.As(&mt))) mt->SetMultithreadProtected(TRUE);
        UINT token = 0;
        ComPtr<IMFDXGIDeviceManager> mgr;
        hr = MFCreateDXGIDeviceManager(&token, &mgr);
        if (FAILED(hr)) return hr;
        hr = mgr->ResetDevice(dev.Get(), token);
        if (FAILED(hr)) return hr;
        out.device = dev;
        out.context = ctx;
        out.manager = mgr;
        out.reset_token = token;
        out.adapter_name = c.desc.Description;
        out.vendor_id = c.desc.VendorId;
        out.luid = c.desc.AdapterLuid;
        Trace(L"D3D11 device on %s (vendor 0x%04X)", c.desc.Description, c.desc.VendorId);
        return S_OK;
    }
    return DXGI_ERROR_NOT_FOUND;
}

HRESULT GetSharedCodecD3D(CodecD3D& out) {
    static std::mutex m;
    static CodecD3D* cached = new CodecD3D(); // intentionally never destroyed (process lifetime)
    std::lock_guard<std::mutex> lock(m);
    if (cached->device && cached->device->GetDeviceRemovedReason() != S_OK) {
        Trace(L"shared codec device was removed; re-creating");
        *cached = CodecD3D{};
    }
    if (!cached->device) {
        CodecD3D fresh;
        const HRESULT hr = CreateCodecD3D(fresh);
        if (FAILED(hr)) return hr;
        *cached = fresh;
    }
    out = *cached;
    return S_OK;
}

} // namespace lcm::codec
