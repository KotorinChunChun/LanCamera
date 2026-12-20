// LanCamera virtual camera: media source. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "media_source.h"
#include <ksmedia.h>

namespace lcmvcam {

// PINNAME_VIDEO_CAPTURE {FB6C4281-0353-11D1-905F-0000C0CC16BA}
static const GUID kPinNameVideoCapture = {0xfb6c4281, 0x0353, 0x11d1, {0x90, 0x5f, 0x00, 0x00, 0xc0, 0xcc, 0x16, 0xba}};

HRESULT CreateOutputMediaType(int32_t width, int32_t height, IMFMediaType** out) {
    ComPtr<IMFMediaType> t;
    HRESULT hr = MFCreateMediaType(&t);
    if (FAILED(hr)) return hr;
    const UINT32 sample_size = static_cast<UINT32>(width) * static_cast<UINT32>(height) * 3 / 2;
    if (SUCCEEDED(hr)) hr = t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    if (SUCCEEDED(hr)) hr = t->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    if (SUCCEEDED(hr)) hr = MFSetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, static_cast<UINT32>(width), static_cast<UINT32>(height));
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(t.Get(), MF_MT_FRAME_RATE, 30, 1);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(t.Get(), MF_MT_FRAME_RATE_RANGE_MAX, 30, 1);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(t.Get(), MF_MT_FRAME_RATE_RANGE_MIN, 30, 1);
    if (SUCCEEDED(hr)) hr = MFSetAttributeRatio(t.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE);
    if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_FIXED_SIZE_SAMPLES, TRUE);
    if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_SAMPLE_SIZE, sample_size);
    if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_DEFAULT_STRIDE, static_cast<UINT32>(width));
    if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_AVG_BITRATE, sample_size * 8 * 30);
    // The producer renders BT.709 limited range (see lancamera_media.h).
    if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
    if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709);
    if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709);
    if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709);
    if (SUCCEEDED(hr)) hr = t->SetUINT32(MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, MFFrameSourceTypes_Color);
    if (FAILED(hr)) return hr;
    *out = t.Detach();
    return S_OK;
}

HRESULT ValidateOutputMediaType(IMFMediaType* type, int32_t* width, int32_t* height) {
    if (!type) return E_POINTER;
    GUID major{}, sub{};
    if (FAILED(type->GetGUID(MF_MT_MAJOR_TYPE, &major)) || major != MFMediaType_Video) return MF_E_INVALIDMEDIATYPE;
    if (FAILED(type->GetGUID(MF_MT_SUBTYPE, &sub)) || sub != MFVideoFormat_NV12) return MF_E_INVALIDMEDIATYPE;
    UINT32 w = 0, h = 0;
    if (FAILED(MFGetAttributeSize(type, MF_MT_FRAME_SIZE, &w, &h))) return MF_E_INVALIDMEDIATYPE;
    for (const auto& f : kOutputFormats) {
        if (static_cast<UINT32>(f.width) == w && static_cast<UINT32>(f.height) == h) {
            UINT32 num = 0, den = 0;
            if (SUCCEEDED(MFGetAttributeRatio(type, MF_MT_FRAME_RATE, &num, &den)) && (den == 0 || num != 30 * den)) {
                return MF_E_INVALIDMEDIATYPE;
            }
            *width = f.width;
            *height = f.height;
            return S_OK;
        }
    }
    return MF_E_INVALIDMEDIATYPE;
}

MediaSource::~MediaSource() {
    Shutdown();
    if (mf_started_) MFShutdown();
}

HRESULT MediaSource::RuntimeClassInitialize(const std::wstring& channel) {
    // Ref-counted; the Frame Server has already started MF, tests may not have.
    HRESULT hr = MFStartup(MF_VERSION, MFSTARTUP_LITE);
    if (FAILED(hr)) return hr;
    mf_started_ = true;
    hr = MFCreateEventQueue(&queue_);
    if (FAILED(hr)) return hr;
    hr = MFCreateAttributes(&source_attributes_, 4);
    if (FAILED(hr)) return hr;
    hr = MFCreateAttributes(&stream_attributes_, 8);
    if (FAILED(hr)) return hr;
    if (SUCCEEDED(hr)) hr = stream_attributes_->SetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, kPinNameVideoCapture);
    if (SUCCEEDED(hr)) hr = stream_attributes_->SetUINT32(MF_DEVICESTREAM_STREAM_ID, kStreamId);
    if (SUCCEEDED(hr)) hr = stream_attributes_->SetUINT32(MF_DEVICESTREAM_FRAMESERVER_SHARED, 1);
    if (SUCCEEDED(hr)) hr = stream_attributes_->SetUINT32(MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, MFFrameSourceTypes_Color);
    if (FAILED(hr)) return hr;

    constexpr DWORD kTypeCount = ARRAYSIZE(kOutputFormats);
    ComPtr<IMFMediaType> types[kTypeCount];
    IMFMediaType* raw[kTypeCount] = {};
    for (DWORD i = 0; i < kTypeCount; ++i) {
        hr = CreateOutputMediaType(kOutputFormats[i].width, kOutputFormats[i].height, &types[i]);
        if (FAILED(hr)) return hr;
        raw[i] = types[i].Get();
    }
    hr = MFCreateStreamDescriptor(kStreamId, kTypeCount, raw, &sd_);
    if (FAILED(hr)) return hr;
    hr = stream_attributes_->CopyAllItems(sd_.Get());
    if (FAILED(hr)) return hr;
    ComPtr<IMFMediaTypeHandler> handler;
    hr = sd_->GetMediaTypeHandler(&handler);
    if (SUCCEEDED(hr)) hr = handler->SetCurrentMediaType(raw[0]);
    if (FAILED(hr)) return hr;
    IMFStreamDescriptor* sds[1] = {sd_.Get()};
    hr = MFCreatePresentationDescriptor(1, sds, &pd_);
    if (SUCCEEDED(hr)) hr = pd_->SelectStream(0);
    if (FAILED(hr)) return hr;
    hr = wrl::MakeAndInitialize<MediaStream>(&stream_, this, sd_.Get(), channel);
    if (FAILED(hr)) return hr;
    Trace(L"media source created");
    return S_OK;
}

#define LCM_SOURCE_QUEUE_OR_SHUTDOWN(q)               \
    ComPtr<IMFMediaEventQueue> q;                     \
    {                                                 \
        std::lock_guard<std::mutex> lock_(mutex_);    \
        if (shutdown_ || !queue_) return MF_E_SHUTDOWN; \
        q = queue_;                                   \
    }

// IMFMediaEventGenerator
IFACEMETHODIMP MediaSource::GetEvent(DWORD flags, IMFMediaEvent** event) {
    LCM_SOURCE_QUEUE_OR_SHUTDOWN(q);
    return q->GetEvent(flags, event);
}
IFACEMETHODIMP MediaSource::BeginGetEvent(IMFAsyncCallback* callback, IUnknown* state) {
    LCM_SOURCE_QUEUE_OR_SHUTDOWN(q);
    return q->BeginGetEvent(callback, state);
}
IFACEMETHODIMP MediaSource::EndGetEvent(IMFAsyncResult* result, IMFMediaEvent** event) {
    LCM_SOURCE_QUEUE_OR_SHUTDOWN(q);
    return q->EndGetEvent(result, event);
}
IFACEMETHODIMP MediaSource::QueueEvent(MediaEventType met, REFGUID ext, HRESULT status, const PROPVARIANT* pv) {
    LCM_SOURCE_QUEUE_OR_SHUTDOWN(q);
    return q->QueueEventParamVar(met, ext, status, pv);
}

// IMFMediaSource
IFACEMETHODIMP MediaSource::GetCharacteristics(DWORD* characteristics) {
    if (!characteristics) return E_POINTER;
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    *characteristics = MFMEDIASOURCE_IS_LIVE;
    return S_OK;
}

IFACEMETHODIMP MediaSource::CreatePresentationDescriptor(IMFPresentationDescriptor** pd) {
    if (!pd) return E_POINTER;
    *pd = nullptr;
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    return pd_->Clone(pd);
}

IFACEMETHODIMP MediaSource::Start(IMFPresentationDescriptor* pd, const GUID* time_format, const PROPVARIANT* start) {
    if (!pd) return E_INVALIDARG;
    if (time_format && *time_format != GUID_NULL) return MF_E_UNSUPPORTED_TIME_FORMAT;
    if (start && start->vt != VT_EMPTY && start->vt != VT_I8) return MF_E_UNSUPPORTED_TIME_FORMAT;
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    DWORD count = 0;
    HRESULT hr = pd->GetStreamDescriptorCount(&count);
    if (FAILED(hr)) return hr;
    if (count != 1) return E_INVALIDARG;
    BOOL selected = FALSE;
    ComPtr<IMFStreamDescriptor> sd;
    hr = pd->GetStreamDescriptorByIndex(0, &selected, &sd);
    if (FAILED(hr)) return hr;
    DWORD id = 0;
    hr = sd->GetStreamIdentifier(&id);
    if (FAILED(hr)) return hr;
    if (id != kStreamId) return MF_E_INVALIDSTREAMNUMBER;
    if (selected) {
        ComPtr<IMFMediaTypeHandler> handler;
        ComPtr<IMFMediaType> type;
        hr = sd->GetMediaTypeHandler(&handler);
        if (SUCCEEDED(hr)) hr = handler->GetCurrentMediaType(&type);
        if (FAILED(hr)) return hr;
        int32_t w = 0, h = 0;
        hr = ValidateOutputMediaType(type.Get(), &w, &h);
        if (FAILED(hr)) return hr;
        // Keep our own descriptor in sync with the negotiated type.
        ComPtr<IMFMediaTypeHandler> own_handler;
        if (SUCCEEDED(sd_->GetMediaTypeHandler(&own_handler))) own_handler->SetCurrentMediaType(type.Get());
        hr = queue_->QueueEventParamUnk(stream_announced_ ? MEUpdatedStream : MENewStream, GUID_NULL, S_OK,
                                        static_cast<IMFMediaStream*>(stream_.Get()));
        if (FAILED(hr)) return hr;
        stream_announced_ = true;
        hr = stream_->StartStream(type.Get());
        if (FAILED(hr)) return hr;
    } else if (stream_->IsRunning()) {
        hr = stream_->StopStream(true);
        if (FAILED(hr)) return hr;
    }
    started_ = true;
    PROPVARIANT var;
    PropVariantInit(&var);
    var.vt = VT_I8;
    var.hVal.QuadPart = (start && start->vt == VT_I8) ? start->hVal.QuadPart : 0;
    return queue_->QueueEventParamVar(MESourceStarted, GUID_NULL, S_OK, &var);
}

IFACEMETHODIMP MediaSource::Stop() {
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    if (stream_->IsRunning()) {
        const HRESULT hr = stream_->StopStream(true);
        if (FAILED(hr)) return hr;
    }
    started_ = false;
    return queue_->QueueEventParamVar(MESourceStopped, GUID_NULL, S_OK, nullptr);
}

IFACEMETHODIMP MediaSource::Pause() {
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    return MF_E_INVALID_STATE_TRANSITION; // live source: no pause
}

IFACEMETHODIMP MediaSource::Shutdown() {
    ComPtr<MediaStream> stream;
    ComPtr<IMFMediaEventQueue> queue;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (shutdown_) return MF_E_SHUTDOWN;
        shutdown_ = true;
        stream = std::move(stream_);
        queue = std::move(queue_);
    }
    if (stream) stream->ShutdownStream();
    if (queue) queue->Shutdown();
    std::lock_guard<std::mutex> lock(mutex_);
    pd_.Reset();
    sd_.Reset();
    d3d_manager_.Reset();
    Trace(L"media source shut down");
    return S_OK;
}

// IMFMediaSourceEx
IFACEMETHODIMP MediaSource::GetSourceAttributes(IMFAttributes** attributes) {
    if (!attributes) return E_POINTER;
    *attributes = nullptr;
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    return source_attributes_.CopyTo(attributes);
}

IFACEMETHODIMP MediaSource::GetStreamAttributes(DWORD stream_id, IMFAttributes** attributes) {
    if (!attributes) return E_POINTER;
    *attributes = nullptr;
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    if (stream_id != kStreamId) return MF_E_INVALIDSTREAMNUMBER;
    return stream_attributes_.CopyTo(attributes);
}

IFACEMETHODIMP MediaSource::SetD3DManager(IUnknown* manager) {
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    // Samples are produced in system memory; the manager is only kept so a
    // provided allocator bound to it stays valid.
    d3d_manager_ = manager;
    return S_OK;
}

// IMFGetService
IFACEMETHODIMP MediaSource::GetService(REFGUID, REFIID, LPVOID* object) {
    if (!object) return E_POINTER;
    *object = nullptr;
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    return MF_E_UNSUPPORTED_SERVICE;
}

// IKsControl: no camera controls are exposed.
IFACEMETHODIMP MediaSource::KsProperty(PKSPROPERTY, ULONG, LPVOID, ULONG, ULONG* returned) {
    if (returned) *returned = 0;
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}
IFACEMETHODIMP MediaSource::KsMethod(PKSMETHOD, ULONG, LPVOID, ULONG, ULONG* returned) {
    if (returned) *returned = 0;
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}
IFACEMETHODIMP MediaSource::KsEvent(PKSEVENT, ULONG, LPVOID, ULONG, ULONG* returned) {
    if (returned) *returned = 0;
    return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND);
}

// IMFSampleAllocatorControl
IFACEMETHODIMP MediaSource::SetDefaultAllocator(DWORD stream_id, IUnknown* allocator) {
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    if (stream_id != kStreamId) return MF_E_INVALIDSTREAMNUMBER;
    return stream_->SetAllocator(allocator);
}

IFACEMETHODIMP MediaSource::GetAllocatorUsage(DWORD stream_id, DWORD* input_stream_id, MFSampleAllocatorUsage* usage) {
    if (!input_stream_id || !usage) return E_POINTER;
    std::lock_guard<std::mutex> lock(mutex_);
    if (shutdown_) return MF_E_SHUTDOWN;
    if (stream_id != kStreamId) return MF_E_INVALIDSTREAMNUMBER;
    *input_stream_id = stream_id;
    *usage = MFSampleAllocatorUsage_UsesProvidedAllocator;
    return S_OK;
}

// ILcmVcamDiagnostics
IFACEMETHODIMP MediaSource::GetStats(Stats* out) {
    if (!out) return E_POINTER;
    ComPtr<MediaStream> stream;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (shutdown_) return MF_E_SHUTDOWN;
        stream = stream_;
    }
    stream->GetStats(out);
    return S_OK;
}

} // namespace lcmvcam
