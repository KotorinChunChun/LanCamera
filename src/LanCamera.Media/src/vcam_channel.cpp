// Virtual camera channel: producer (writer) and test inspector (reader). Copyright (c) 2026 KotorinChunChun. MIT License.
#include "common.h"
#include "vcam_shm.h"
#include "vcam_logon.h"
#include <memory>
#include <mutex>
#include <new>

struct lcm_vcam_writer {
    std::mutex mutex;
    lcvcam::Producer producer;
    lcm::FrameRef scaled; // reused scale target
};

struct lcm_vcam_reader {
    lcvcam::Consumer consumer;
    int32_t width = 0;
    int32_t height = 0;
    int64_t last_seq = 0;
    std::unique_ptr<uint8_t[]> buffer;
};

using namespace lcm;

LCM_API lcm_result LCM_CALL lcm_vcam_writer_create(const wchar_t* channel, lcm_vcam_writer** out_writer) {
    if (!channel || !out_writer) return E_POINTER;
    *out_writer = nullptr;
    wchar_t probe[160];
    if (!lcvcam::BuildObjectName(channel, false, L"Map", probe, ARRAYSIZE(probe))) return Fail(E_INVALIDARG, L"invalid channel name");
    if (lcvcam::Scoped(channel)) return E_ACCESSDENIED;
    wchar_t scoped[80]{};
    if (_wcsicmp(channel, LCM_VCAM_CHANNEL) == 0) {
        wchar_t logon[48]{};
        const HRESULT hr = lcvcam::GetLogon(logon);
        if (FAILED(hr)) return hr;
        if (swprintf_s(scoped, L"%s%s", lcvcam::kPrefix, logon) <= 0) return E_INVALIDARG;
        channel = scoped;
    }
    auto* w = new (std::nothrow) lcm_vcam_writer();
    if (!w) return E_OUTOFMEMORY;
    w->producer.SetChannel(channel);
    *out_writer = w;
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_vcam_writer_write(lcm_vcam_writer* writer, const lcm_frame* frame) {
    if (!writer || !frame) return E_POINTER;
    std::lock_guard<std::mutex> lock(writer->mutex);
    if (writer->producer.EnsureOpen() != S_OK) return S_FALSE;
    const Frame* f = AsFrame(frame);
    int32_t rw = 0, rh = 0;
    bool active = false;
    writer->producer.GetRequest(&rw, &rh, &active);
    const Frame* src = f;
    if (rw > 0 && rh > 0 && rw <= lcvcam::kMaxWidth && rh <= lcvcam::kMaxHeight && (rw != f->width || rh != f->height)) {
        if (!writer->scaled || writer->scaled->width != rw || writer->scaled->height != rh) {
            writer->scaled = FrameRef(AllocFrame(rw, rh));
            if (!writer->scaled) return E_OUTOFMEMORY;
        }
        Nv12ScaleCpu(f, 0, 0, 1, 1, writer->scaled.Get());
        src = writer->scaled.Get();
    }
    const HRESULT hr = writer->producer.Write(src->Y(), src->UV(), src->stride, src->width, src->height, src->capture_100ns,
                                              src->sequence, src->origin_id, src->flags);
    if (FAILED(hr)) return Fail(hr, L"vcam write failed");
    return hr;
}

LCM_API lcm_result LCM_CALL lcm_vcam_writer_get_request(lcm_vcam_writer* writer, int32_t* width, int32_t* height, int32_t* consumer_active) {
    if (!writer) return E_POINTER;
    std::lock_guard<std::mutex> lock(writer->mutex);
    if (width) *width = 0;
    if (height) *height = 0;
    if (consumer_active) *consumer_active = 0;
    if (writer->producer.EnsureOpen() != S_OK) return S_FALSE;
    int32_t w = 0, h = 0;
    bool a = false;
    writer->producer.GetRequest(&w, &h, &a);
    writer->producer.Heartbeat();
    if (width) *width = w;
    if (height) *height = h;
    if (consumer_active) *consumer_active = a ? 1 : 0;
    return S_OK;
}

LCM_API int32_t LCM_CALL lcm_vcam_writer_owner_busy(lcm_vcam_writer* writer) {
    if (!writer) return 0;
    std::lock_guard<std::mutex> lock(writer->mutex);
    return writer->producer.owner_busy() ? 1 : 0;
}

LCM_API void LCM_CALL lcm_vcam_writer_close(lcm_vcam_writer* writer) { delete writer; }

LCM_API lcm_result LCM_CALL lcm_vcam_reader_create(const wchar_t* channel, int32_t width, int32_t height, lcm_vcam_reader** out_reader) {
    if (!channel || !out_reader) return E_POINTER;
    *out_reader = nullptr;
    if (width <= 0 || height <= 0 || (width & 1) || (height & 1) || width > lcvcam::kMaxWidth || height > lcvcam::kMaxHeight) {
        return Fail(E_INVALIDARG, L"invalid inspector size");
    }
    auto r = std::make_unique<lcm_vcam_reader>();
    const HRESULT hr = r->consumer.Create(channel, true);
    if (FAILED(hr)) return Fail(hr, L"cannot create inspector channel");
    r->width = width;
    r->height = height;
    r->buffer.reset(new (std::nothrow) uint8_t[static_cast<size_t>(width) * height * 3 / 2]);
    if (!r->buffer) return E_OUTOFMEMORY;
    r->consumer.SetRequest(width, height, true);
    *out_reader = r.release();
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_vcam_reader_read(lcm_vcam_reader* reader, int32_t stale_after_ms, int32_t* producer_alive, lcm_frame** out_frame) {
    if (!reader || !out_frame) return E_POINTER;
    *out_frame = nullptr;
    reader->consumer.Heartbeat();
    bool alive = false;
    lcvcam::SlotHeader meta{};
    const HRESULT hr = reader->consumer.ReadLatest(reader->buffer.get(), reader->width, reader->height,
                                                   static_cast<int64_t>(stale_after_ms) * 10'000, &reader->last_seq, &alive, &meta);
    if (producer_alive) *producer_alive = alive ? 1 : 0;
    if (hr != S_OK) return S_FALSE;
    Frame* f = AllocFrame(reader->width, reader->height);
    if (!f) return E_OUTOFMEMORY;
    const uint8_t* src = reader->buffer.get();
    for (int32_t r = 0; r < reader->height; ++r) memcpy(f->Y() + static_cast<size_t>(r) * f->stride, src + static_cast<size_t>(r) * reader->width, reader->width);
    const uint8_t* suv = src + static_cast<size_t>(reader->width) * reader->height;
    for (int32_t r = 0; r < reader->height / 2; ++r) memcpy(f->UV() + static_cast<size_t>(r) * f->stride, suv + static_cast<size_t>(r) * reader->width, reader->width);
    f->capture_100ns = meta.capture_100ns;
    f->sequence = meta.frame_sequence;
    f->origin_id = meta.origin_id;
    f->flags = meta.flags;
    *out_frame = AsHandle(f);
    return S_OK;
}

LCM_API int64_t LCM_CALL lcm_vcam_reader_sequence(const lcm_vcam_reader* reader) { return reader ? reader->last_seq : 0; }
LCM_API void LCM_CALL lcm_vcam_reader_close(lcm_vcam_reader* reader) { delete reader; }
