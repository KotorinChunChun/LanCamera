// JPEG for the browser page (WIC). Copyright (c) 2026 KotorinChunChun. MIT License.
#include "common.h"
#include <wincodec.h>
#include <wrl/client.h>
#include <algorithm>
#include <cstring>
#include <new>
#include <vector>

using Microsoft::WRL::ComPtr;
using namespace lcm;

namespace {

constexpr UINT kMaxDecodeWidth = 1920;
constexpr UINT kMaxDecodeHeight = 1920;

HRESULT CreateFactory(ComPtr<IWICImagingFactory>& factory) {
    return CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory));
}

lcm_result EncodeBgra(const uint8_t* bgra, int32_t stride, int32_t width, int32_t height, int32_t quality,
                      uint8_t* dst, int32_t capacity, int32_t* out_size) {
    ComThread com;
    ComPtr<IWICImagingFactory> factory;
    HRESULT hr = CreateFactory(factory);
    if (FAILED(hr)) return Fail(hr, L"jpeg: WIC factory");
    // Writing into the caller's buffer bounds the output.
    ComPtr<IWICStream> stream;
    if (FAILED(hr = factory->CreateStream(&stream))) return Fail(hr, L"jpeg: stream");
    if (FAILED(hr = stream->InitializeFromMemory(dst, static_cast<DWORD>(capacity)))) return Fail(hr, L"jpeg: stream memory");
    ComPtr<IWICBitmapEncoder> encoder;
    if (FAILED(hr = factory->CreateEncoder(GUID_ContainerFormatJpeg, nullptr, &encoder))) return Fail(hr, L"jpeg: encoder");
    if (FAILED(hr = encoder->Initialize(stream.Get(), WICBitmapEncoderNoCache))) return Fail(hr, L"jpeg: encoder init");
    ComPtr<IWICBitmapFrameEncode> frame;
    ComPtr<IPropertyBag2> props;
    if (FAILED(hr = encoder->CreateNewFrame(&frame, &props))) return Fail(hr, L"jpeg: frame");
    PROPBAG2 option{};
    wchar_t name[] = L"ImageQuality";
    option.pstrName = name;
    VARIANT value{};
    value.vt = VT_R4;
    value.fltVal = static_cast<float>(std::clamp(quality, 1, 100)) / 100.0f;
    if (FAILED(hr = props->Write(1, &option, &value))) return Fail(hr, L"jpeg: quality");
    if (FAILED(hr = frame->Initialize(props.Get()))) return Fail(hr, L"jpeg: frame init");
    if (FAILED(hr = frame->SetSize(static_cast<UINT>(width), static_cast<UINT>(height)))) return Fail(hr, L"jpeg: size");
    WICPixelFormatGUID format = GUID_WICPixelFormat24bppBGR;
    if (FAILED(hr = frame->SetPixelFormat(&format))) return Fail(hr, L"jpeg: format");
    if (format != GUID_WICPixelFormat24bppBGR) return Fail(E_UNEXPECTED, L"jpeg: format not supported");
    const UINT row = static_cast<UINT>((width * 3 + 3) & ~3);
    std::vector<uint8_t> bgr(static_cast<size_t>(row) * height);
    for (int32_t y = 0; y < height; ++y) {
        const uint8_t* s = bgra + static_cast<size_t>(stride) * y;
        uint8_t* d = bgr.data() + static_cast<size_t>(row) * y;
        for (int32_t x = 0; x < width; ++x, s += 4, d += 3) {
            d[0] = s[0];
            d[1] = s[1];
            d[2] = s[2];
        }
    }
    if (FAILED(hr = frame->WritePixels(static_cast<UINT>(height), row, static_cast<UINT>(bgr.size()), bgr.data()))) return Fail(hr, L"jpeg: pixels");
    if (FAILED(hr = frame->Commit())) return Fail(hr, L"jpeg: frame commit");
    if (FAILED(hr = encoder->Commit())) return Fail(hr, L"jpeg: commit");
    ULARGE_INTEGER pos{};
    if (FAILED(hr = stream->Seek({}, STREAM_SEEK_CUR, &pos))) return Fail(hr, L"jpeg: length");
    // A full memory stream does not fail reliably: a complete picture always ends with the EOI marker.
    const int64_t size = static_cast<int64_t>(pos.QuadPart);
    if (size < 4 || size > capacity || dst[size - 2] != 0xFF || dst[size - 1] != 0xD9)
        return Fail(HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER), L"jpeg: buffer too small");
    *out_size = static_cast<int32_t>(size);
    return S_OK;
}

bool ValidSize(int32_t w, int32_t h) { return w >= 2 && h >= 2 && w <= 4096 && h <= 4096; }

} // namespace

LCM_API lcm_result LCM_CALL lcm_jpeg_from_bgra(const uint8_t* bgra, int32_t stride, int32_t width, int32_t height, int32_t quality,
                                               uint8_t* dst, int32_t capacity, int32_t* out_size) {
    if (!bgra || !dst || !out_size) return E_POINTER;
    *out_size = 0;
    if (!ValidSize(width, height) || stride < width * 4 || capacity <= 0) return Fail(E_INVALIDARG, L"jpeg: invalid size");
    try {
        return EncodeBgra(bgra, stride, width, height, quality, dst, capacity, out_size);
    } catch (const std::bad_alloc&) {
        return Fail(E_OUTOFMEMORY, L"jpeg: out of memory");
    }
}

LCM_API lcm_result LCM_CALL lcm_jpeg_from_frame(const lcm_frame* frame, int32_t width, int32_t height, int32_t quality,
                                                uint8_t* dst, int32_t capacity, int32_t* out_size) {
    if (!frame || !dst || !out_size) return E_POINTER;
    *out_size = 0;
    if (!ValidSize(width, height) || capacity <= 0) return Fail(E_INVALIDARG, L"jpeg: invalid size");
    try {
        std::vector<uint8_t> bgra(static_cast<size_t>(width) * height * 4);
        Nv12ToBgraScaled(AsFrame(frame), bgra.data(), width * 4, width, height);
        return EncodeBgra(bgra.data(), width * 4, width, height, quality, dst, capacity, out_size);
    } catch (const std::bad_alloc&) {
        return Fail(E_OUTOFMEMORY, L"jpeg: out of memory");
    }
}

LCM_API lcm_result LCM_CALL lcm_frame_from_jpeg(const uint8_t* data, int32_t size, lcm_frame** out_frame) {
    if (!data || !out_frame) return E_POINTER;
    *out_frame = nullptr;
    // The sender is another device: accept only a JPEG stream of a bounded size, checked before any pixel is decoded.
    if (size < 4 || data[0] != 0xFF || data[1] != 0xD8) return Fail(E_INVALIDARG, L"jpeg: not a JPEG");
    try {
        ComThread com;
        ComPtr<IWICImagingFactory> factory;
        HRESULT hr = CreateFactory(factory);
        if (FAILED(hr)) return Fail(hr, L"jpeg: WIC factory");
        ComPtr<IWICStream> stream;
        if (FAILED(hr = factory->CreateStream(&stream))) return Fail(hr, L"jpeg: stream");
        if (FAILED(hr = stream->InitializeFromMemory(const_cast<uint8_t*>(data), static_cast<DWORD>(size)))) return Fail(hr, L"jpeg: stream memory");
        ComPtr<IWICBitmapDecoder> decoder;
        if (FAILED(hr = factory->CreateDecoder(GUID_ContainerFormatJpeg, nullptr, &decoder))) return Fail(hr, L"jpeg: decoder");
        if (FAILED(hr = decoder->Initialize(stream.Get(), WICDecodeMetadataCacheOnDemand))) return Fail(hr, L"jpeg: header");
        ComPtr<IWICBitmapFrameDecode> source;
        if (FAILED(hr = decoder->GetFrame(0, &source))) return Fail(hr, L"jpeg: frame");
        UINT w = 0, h = 0;
        if (FAILED(hr = source->GetSize(&w, &h))) return Fail(hr, L"jpeg: size");
        if (w < 16 || h < 16 || w > kMaxDecodeWidth || h > kMaxDecodeHeight || (w & 1) || (h & 1)) return Fail(E_INVALIDARG, L"jpeg: unsupported size");
        ComPtr<IWICBitmapSource> converted;
        if (FAILED(hr = WICConvertBitmapSource(GUID_WICPixelFormat32bppBGR, source.Get(), &converted))) return Fail(hr, L"jpeg: convert");
        const UINT stride = w * 4;
        std::vector<uint8_t> bgra(static_cast<size_t>(stride) * h);
        if (FAILED(hr = converted->CopyPixels(nullptr, stride, static_cast<UINT>(bgra.size()), bgra.data()))) return Fail(hr, L"jpeg: decode");
        FrameRef frame(AllocFrame(static_cast<int32_t>(w), static_cast<int32_t>(h)));
        if (!frame) return Fail(E_OUTOFMEMORY, L"jpeg: frame memory");
        BgraToNv12(bgra.data(), static_cast<int32_t>(stride), static_cast<int32_t>(w), static_cast<int32_t>(h), frame.Get());
        frame->flags = LCM_FRAME_FLAG_DECODED; // sticky: received video is never sent on
        *out_frame = AsHandle(frame.Detach());
        return S_OK;
    } catch (const std::bad_alloc&) {
        return Fail(E_OUTOFMEMORY, L"jpeg: out of memory");
    }
}
