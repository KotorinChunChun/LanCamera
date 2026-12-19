// Capture device enumeration, classification and format listing. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "common.h"
#include "cap_internal.h"
#include "cap_device_classify.h"
#include <mferror.h>
#include <cwchar>
#include <new>

using Microsoft::WRL::ComPtr;

namespace lcm::cap {

uint32_t SubtypeToFourcc(const GUID& subtype) {
    if (subtype == MFVideoFormat_RGB32) return LCM_FOURCC('R', 'G', 'B', '4');
    if (subtype == MFVideoFormat_RGB24) return LCM_FOURCC('R', 'G', 'B', '3');
    // FOURCC-based subtypes share the base GUID {xxxxxxxx-0000-0010-8000-00AA00389B71}.
    return subtype.Data1;
}

static HRESULT VideoCaptureAttributes(ComPtr<IMFAttributes>& attrs, UINT32 extra) {
    HRESULT hr = MFCreateAttributes(&attrs, 1 + extra);
    if (SUCCEEDED(hr)) hr = attrs->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);
    return hr;
}

HRESULT CreateDeviceSource(const wchar_t* device_id, ComPtr<IMFMediaSource>& source) {
    source.Reset();
    if (!device_id || !*device_id) return E_INVALIDARG;
    ComPtr<IMFAttributes> attrs;
    HRESULT hr = VideoCaptureAttributes(attrs, 1);
    if (SUCCEEDED(hr)) hr = attrs->SetString(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK, device_id);
    if (SUCCEEDED(hr)) hr = MFCreateDeviceSource(attrs.Get(), &source);
    return hr;
}

HRESULT ReadFormats(IMFMediaSource* source, std::vector<lcm_format>& out) {
    out.clear();
    ComPtr<IMFPresentationDescriptor> pd;
    HRESULT hr = source->CreatePresentationDescriptor(&pd);
    if (FAILED(hr)) return hr;
    DWORD streams = 0;
    pd->GetStreamDescriptorCount(&streams);
    for (DWORD s = 0; s < streams; ++s) {
        BOOL selected = FALSE;
        ComPtr<IMFStreamDescriptor> sd;
        if (FAILED(pd->GetStreamDescriptorByIndex(s, &selected, &sd))) continue;
        ComPtr<IMFMediaTypeHandler> handler;
        if (FAILED(sd->GetMediaTypeHandler(&handler))) continue;
        GUID major{};
        if (FAILED(handler->GetMajorType(&major)) || major != MFMediaType_Video) continue;
        DWORD types = 0;
        handler->GetMediaTypeCount(&types);
        for (DWORD i = 0; i < types; ++i) {
            ComPtr<IMFMediaType> mt;
            if (FAILED(handler->GetMediaTypeByIndex(i, &mt))) continue;
            GUID sub{};
            mt->GetGUID(MF_MT_SUBTYPE, &sub);
            UINT32 w = 0, h = 0, num = 0, den = 0;
            MFGetAttributeSize(mt.Get(), MF_MT_FRAME_SIZE, &w, &h);
            MFGetAttributeRatio(mt.Get(), MF_MT_FRAME_RATE, &num, &den);
            lcm_format f{};
            f.index = static_cast<int32_t>(i);
            f.subtype = SubtypeToFourcc(sub);
            f.width = static_cast<int32_t>(w);
            f.height = static_cast<int32_t>(h);
            f.fps_num = static_cast<int32_t>(num);
            f.fps_den = static_cast<int32_t>(den);
            out.push_back(f);
        }
        return S_OK; // first video stream only (capture uses MF_SOURCE_READER_FIRST_VIDEO_STREAM)
    }
    return MF_E_INVALIDSTREAMNUMBER;
}

static std::wstring GetString(IMFActivate* a, const GUID& key) {
    WCHAR* s = nullptr;
    UINT32 len = 0;
    std::wstring r;
    if (SUCCEEDED(a->GetAllocatedString(key, &s, &len)) && s) {
        r.assign(s, len);
        CoTaskMemFree(s);
    }
    return r;
}

HRESULT EnumerateDevices(std::vector<lcm_device_info>& out) {
    out.clear();
    ComPtr<IMFAttributes> attrs;
    HRESULT hr = VideoCaptureAttributes(attrs, 0);
    if (FAILED(hr)) return hr;
    IMFActivate** devices = nullptr;
    UINT32 n = 0;
    hr = MFEnumDeviceSources(attrs.Get(), &devices, &n);
    if (FAILED(hr)) return hr;
    for (UINT32 i = 0; i < n; ++i) {
        const std::wstring link = GetString(devices[i], MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK);
        const std::wstring name = GetString(devices[i], MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME);
        devices[i]->Release();
        if (link.empty()) continue;
        lcm_device_info info{};
        wcsncpy_s(info.id, link.c_str(), _TRUNCATE);
        wcsncpy_s(info.name, name.c_str(), _TRUNCATE);
        wcsncpy_s(info.hardware_key, HardwareKeyFromSymlink(link.c_str()).c_str(), _TRUNCATE);
        // A link that did not fit cannot be reopened: never treat it as physical.
        info.kind = link.size() >= ARRAYSIZE(info.id) ? LCM_DEVICE_KIND_UNKNOWN : ClassifyDevice(link.c_str(), name.c_str());
        out.push_back(info);
    }
    CoTaskMemFree(devices);
    return S_OK;
}

bool DevicePresent(const wchar_t* device_id) {
    std::vector<lcm_device_info> list;
    if (FAILED(EnumerateDevices(list))) return true; // unknown: do not claim removal
    for (const auto& d : list)
        if (_wcsicmp(d.id, device_id) == 0) return true;
    return false;
}

Frame* AllocFrameUninit(int32_t width, int32_t height) {
    if (width < 2 || height < 2 || width > 8192 || height > 8192 || (width & 1) || (height & 1)) return nullptr;
    const int32_t stride = (width + 63) & ~63; // must match lcm::AllocFrame
    const size_t bytes = static_cast<size_t>(stride) * height * 3 / 2;
    auto* mem = static_cast<uint8_t*>(_aligned_malloc(bytes, 64));
    if (!mem) return nullptr;
    auto* f = new (std::nothrow) Frame();
    if (!f) {
        _aligned_free(mem);
        return nullptr;
    }
    f->width = width;
    f->height = height;
    f->stride = stride;
    f->memory = mem;
    return f;
}

std::wstring GetEnvW(const wchar_t* name) {
    wchar_t buf[256];
    const DWORD n = GetEnvironmentVariableW(name, buf, ARRAYSIZE(buf));
    if (n == 0 || n >= ARRAYSIZE(buf)) return L"";
    return ToLowerW(buf);
}

} // namespace lcm::cap

using namespace lcm;

LCM_API lcm_result LCM_CALL lcm_device_enumerate(lcm_device_info* items, int32_t capacity, int32_t* count) {
    if (!count || capacity < 0 || (capacity > 0 && !items)) return E_POINTER;
    *count = 0;
    ComThread com;
    std::vector<lcm_device_info> list;
    const HRESULT hr = cap::EnumerateDevices(list);
    if (FAILED(hr)) return Fail(hr, L"MFEnumDeviceSources failed");
    *count = static_cast<int32_t>(list.size());
    for (int32_t i = 0; i < capacity && i < *count; ++i) items[i] = list[static_cast<size_t>(i)];
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_device_formats(const wchar_t* device_id, lcm_format* items, int32_t capacity, int32_t* count) {
    if (!device_id || !count || capacity < 0 || (capacity > 0 && !items)) return E_POINTER;
    *count = 0;
    ComThread com;
    ComPtr<IMFMediaSource> source;
    HRESULT hr = cap::CreateDeviceSource(device_id, source);
    if (FAILED(hr)) return Fail(hr, L"MFCreateDeviceSource failed");
    std::vector<lcm_format> formats;
    hr = cap::ReadFormats(source.Get(), formats);
    source->Shutdown();
    if (FAILED(hr)) return Fail(hr, L"reading media types failed");
    *count = static_cast<int32_t>(formats.size());
    for (int32_t i = 0; i < capacity && i < *count; ++i) items[i] = formats[static_cast<size_t>(i)];
    return S_OK;
}
