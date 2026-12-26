// Library init, clock, errors, frames. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "common.h"
#include <mfapi.h>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <algorithm>

namespace lcm {

static thread_local std::wstring t_last_error;

void SetLastErrorMessage(const wchar_t* fmt, ...) {
    wchar_t buf[512];
    va_list ap;
    va_start(ap, fmt);
    _vsnwprintf_s(buf, _TRUNCATE, fmt, ap);
    va_end(ap);
    t_last_error = buf;
}

void ClearLastErrorMessage() { t_last_error.clear(); }

lcm_result Fail(HRESULT hr, const wchar_t* what) {
    SetLastErrorMessage(L"%s (0x%08X)", what, static_cast<unsigned>(hr));
    return hr;
}

int64_t Now100ns() {
    static LARGE_INTEGER freq = [] { LARGE_INTEGER f; QueryPerformanceFrequency(&f); return f; }();
    LARGE_INTEGER c;
    QueryPerformanceCounter(&c);
    const int64_t sec = c.QuadPart / freq.QuadPart;
    const int64_t rem = c.QuadPart % freq.QuadPart;
    return sec * 10'000'000 + rem * 10'000'000 / freq.QuadPart;
}

Frame* AllocFrame(int32_t width, int32_t height) {
    if (width < 2 || height < 2 || width > 8192 || height > 8192 || (width & 1) || (height & 1)) return nullptr;
    const int32_t stride = (width + 63) & ~63;
    const size_t bytes = static_cast<size_t>(stride) * height * 3 / 2;
    auto* mem = static_cast<uint8_t*>(_aligned_malloc(bytes, 64));
    if (!mem) return nullptr;
    // Black in limited range: Y=16, UV=128.
    std::memset(mem, 16, static_cast<size_t>(stride) * height);
    std::memset(mem + static_cast<size_t>(stride) * height, 128, static_cast<size_t>(stride) * height / 2);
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

void CopyMeta(const Frame* src, Frame* dst) {
    dst->capture_100ns = src->capture_100ns;
    dst->sequence = src->sequence;
    dst->origin_id = src->origin_id;
    dst->flags = src->flags | (dst->flags & LCM_FRAME_STICKY_MASK);
}

void FrameRef::Reset() {
    if (f_) {
        lcm_frame_release(AsHandle(f_));
        f_ = nullptr;
    }
}

static std::mutex g_init_mutex;
static int g_init_count = 0;

} // namespace lcm

using namespace lcm;

LCM_API lcm_result LCM_CALL lcm_initialize(int32_t api_version) {
    if (api_version != LCM_API_VERSION) return Fail(E_INVALIDARG, L"API version mismatch");
    std::lock_guard<std::mutex> lock(g_init_mutex);
    if (g_init_count++ == 0) {
        const HRESULT hr = MFStartup(MF_VERSION, MFSTARTUP_FULL);
        if (FAILED(hr)) {
            g_init_count = 0;
            return Fail(hr, L"MFStartup failed");
        }
    }
    return S_OK;
}

LCM_API void LCM_CALL lcm_shutdown(void) {
    std::lock_guard<std::mutex> lock(g_init_mutex);
    if (g_init_count > 0 && --g_init_count == 0) MFShutdown();
}

LCM_API int64_t LCM_CALL lcm_clock_now_100ns(void) { return Now100ns(); }

LCM_API void LCM_CALL lcm_last_error_message(wchar_t* buffer, int32_t capacity) {
    if (!buffer || capacity <= 0) return;
    wcsncpy_s(buffer, static_cast<size_t>(capacity), t_last_error.c_str(), _TRUNCATE);
}

LCM_API lcm_result LCM_CALL lcm_frame_alloc(int32_t width, int32_t height, lcm_frame** out_frame) {
    if (!out_frame) return E_POINTER;
    *out_frame = nullptr;
    Frame* f = AllocFrame(width, height);
    if (!f) return Fail(E_INVALIDARG, L"invalid frame size or out of memory");
    *out_frame = AsHandle(f);
    return S_OK;
}

LCM_API void LCM_CALL lcm_frame_addref(lcm_frame* frame) {
    if (frame) AsFrame(frame)->refs.fetch_add(1, std::memory_order_relaxed);
}

LCM_API void LCM_CALL lcm_frame_release(lcm_frame* frame) {
    if (!frame) return;
    Frame* f = AsFrame(frame);
    if (f->refs.fetch_sub(1, std::memory_order_acq_rel) == 1) {
        _aligned_free(f->memory);
        delete f;
    }
}

LCM_API lcm_result LCM_CALL lcm_frame_get_info(const lcm_frame* frame, lcm_frame_info* out_info) {
    if (!frame || !out_info) return E_POINTER;
    const Frame* f = AsFrame(frame);
    out_info->width = f->width;
    out_info->height = f->height;
    out_info->stride = f->stride;
    out_info->fourcc = LCM_FOURCC_NV12;
    out_info->y = f->Y();
    out_info->uv = f->UV();
    out_info->capture_100ns = f->capture_100ns;
    out_info->sequence = f->sequence;
    out_info->origin_id = f->origin_id;
    out_info->flags = f->flags;
    out_info->reserved = 0;
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_frame_set_meta(lcm_frame* frame, int64_t capture_100ns, int64_t sequence, uint64_t origin_id, uint32_t flags) {
    if (!frame) return E_POINTER;
    Frame* f = AsFrame(frame);
    f->capture_100ns = capture_100ns;
    f->sequence = sequence;
    f->origin_id = origin_id;
    f->flags = flags | (f->flags & LCM_FRAME_STICKY_MASK);
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_frame_from_bgra(const uint8_t* bgra, int32_t stride, int32_t width, int32_t height, lcm_frame** out_frame) {
    if (!bgra || !out_frame) return E_POINTER;
    *out_frame = nullptr;
    if (stride < width * 4) return E_INVALIDARG;
    Frame* f = AllocFrame(width, height);
    if (!f) return Fail(E_INVALIDARG, L"invalid frame size");
    BgraToNv12(bgra, stride, width, height, f);
    *out_frame = AsHandle(f);
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_frame_to_bgra(const lcm_frame* frame, uint8_t* dst, int32_t dst_stride, int32_t dst_width, int32_t dst_height) {
    if (!frame || !dst) return E_POINTER;
    if (dst_width <= 0 || dst_height <= 0 || dst_width > 8192 || dst_height > 8192 || dst_stride < dst_width * 4) return E_INVALIDARG;
    Nv12ToBgraScaled(AsFrame(frame), dst, dst_stride, dst_width, dst_height);
    return S_OK;
}

LCM_API lcm_result LCM_CALL lcm_frame_region_to_bgra(const lcm_frame* frame, const lcm_rect_f* region, uint8_t* dst, int32_t dst_stride, int32_t dst_width, int32_t dst_height) {
    if (!frame || !region || !dst) return E_POINTER;
    if (dst_width <= 0 || dst_height <= 0 || dst_width > 8192 || dst_height > 8192 || dst_stride < dst_width * 4) return E_INVALIDARG;
    // Written so that NaN fails too.
    if (!(region->x >= 0 && region->y >= 0 && region->w > 0 && region->h > 0 && region->x + region->w <= 1.001f && region->y + region->h <= 1.001f)) return E_INVALIDARG;
    Nv12ToBgraScaled(AsFrame(frame), dst, dst_stride, dst_width, dst_height, region);
    return S_OK;
}
