// LanCamera virtual camera shared-memory channel. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "vcam_shm.h"
#include "vcam_logon.h"
#include <sddl.h>
#include <cstring>
#include <cwchar>

#pragma comment(lib, "advapi32.lib")

namespace lcvcam {

namespace {
// A writer whose heartbeat is older than this has stopped (crashed or hung): another process may take over.
constexpr int64_t kOwnerStale100ns = 20'000'000;
} // namespace

int64_t Now100ns() {
    static LARGE_INTEGER freq = [] { LARGE_INTEGER f; QueryPerformanceFrequency(&f); return f; }();
    LARGE_INTEGER c;
    QueryPerformanceCounter(&c);
    // Avoid overflow: split into seconds and remainder.
    const int64_t sec = c.QuadPart / freq.QuadPart;
    const int64_t rem = c.QuadPart % freq.QuadPart;
    return sec * 10'000'000 + rem * 10'000'000 / freq.QuadPart;
}

bool BuildObjectName(const wchar_t* channel, bool global, const wchar_t* suffix, wchar_t* out, size_t out_chars) {
    if (!channel || !suffix || !out) return false;
    const size_t len = wcslen(channel);
    if (len == 0 || len > 64) return false;
    for (size_t i = 0; i < len; ++i) {
        const wchar_t c = channel[i];
        const bool ok = (c >= L'A' && c <= L'Z') || (c >= L'a' && c <= L'z') || (c >= L'0' && c <= L'9') || c == L'.' || c == L'_' || c == L'-';
        if (!ok) return false;
    }
    const int n = swprintf_s(out, out_chars, L"%s\\LanCamera.VCam.%s.%s", global ? L"Global" : L"Local", channel, suffix);
    return n > 0;
}

static bool ValidateHeader(const ChannelHeader* h) {
    return h->magic == kMagic && h->version == kVersion && h->header_bytes == sizeof(ChannelHeader) &&
           h->slot_count == kSlotCount && h->max_frame_bytes == kMaxFrameBytes;
}

// ---------------- Consumer ----------------
Consumer::~Consumer() { Close(); }

void Consumer::Close() {
    if (header_) {
        header_->consumer_active = 0;
        UnmapViewOfFile(header_);
        header_ = nullptr;
    }
    if (mapping_) {
        CloseHandle(mapping_);
        mapping_ = nullptr;
    }
}

HRESULT Consumer::Create(const wchar_t* channel, bool local_only) {
    Close();
    wchar_t name[160];
    const bool scoped = Scoped(channel);
    if (scoped && (local_only || !IsLogonSid(channel + ARRAYSIZE(kPrefix) - 1))) return E_ACCESSDENIED;
    for (int pass = scoped ? 0 : 1; pass < (scoped ? 1 : 2); ++pass) {
        const bool global = pass == 0;
        if (!BuildObjectName(channel, global, L"Map", name, ARRAYSIZE(name))) return E_INVALIDARG;
        SECURITY_ATTRIBUTES sa{sizeof(sa), nullptr, FALSE};
        PSECURITY_DESCRIPTOR sd = nullptr;
        if (global) {
            wchar_t acl[160]{};
            if (swprintf_s(acl, L"D:P(A;;GA;;;SY)(A;;GA;;;LS)(A;;GRGW;;;%s)",
                           channel + ARRAYSIZE(kPrefix) - 1) <= 0) return E_ACCESSDENIED;
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    acl, SDDL_REVISION_1, &sd, nullptr)) {
                continue;
            }
            sa.lpSecurityDescriptor = sd;
        }
        HANDLE m = CreateFileMappingW(INVALID_HANDLE_VALUE, global ? &sa : nullptr, PAGE_READWRITE,
                                      static_cast<DWORD>(kMappingBytes >> 32), static_cast<DWORD>(kMappingBytes & 0xFFFFFFFFu), name);
        const DWORD err = GetLastError();
        if (sd) LocalFree(sd);
        if (!m) continue; // e.g. ERROR_ACCESS_DENIED without SeCreateGlobalPrivilege
        auto* h = static_cast<ChannelHeader*>(MapViewOfFile(m, FILE_MAP_ALL_ACCESS, 0, 0, static_cast<SIZE_T>(kMappingBytes)));
        if (!h) {
            CloseHandle(m);
            continue;
        }
        if (err == ERROR_ALREADY_EXISTS && ValidateHeader(h)) {
            // Re-attach (e.g. source re-created inside the same Frame Server): keep data, reset request.
        } else {
            std::memset(h, 0, sizeof(ChannelHeader));
            h->header_bytes = sizeof(ChannelHeader);
            h->slot_count = kSlotCount;
            h->max_frame_bytes = kMaxFrameBytes;
            for (uint32_t i = 0; i < kSlotCount; ++i) h->slots[i].data_offset = SlotDataOffset(i);
            h->version = kVersion;
            MemoryBarrier();
            h->magic = kMagic;
        }
        h->consumer_pid = GetCurrentProcessId();
        mapping_ = m;
        header_ = h;
        global_ = global;
        Heartbeat();
        return S_OK;
    }
    return HRESULT_FROM_WIN32(ERROR_ACCESS_DENIED);
}

void Consumer::SetRequest(int32_t width, int32_t height, bool active) {
    if (!header_) return;
    header_->requested_width = width;
    header_->requested_height = height;
    MemoryBarrier();
    header_->consumer_active = active ? 1 : 0;
}

void Consumer::Heartbeat() {
    if (header_) header_->consumer_heartbeat_100ns = Now100ns();
}

HRESULT Consumer::ReadLatest(uint8_t* dst, int32_t width, int32_t height, int64_t stale_after_100ns,
                             int64_t* last_seq, bool* producer_alive, SlotHeader* out_meta, int32_t dst_stride) {
    if (producer_alive) *producer_alive = false;
    if (!header_ || !dst || width <= 0 || height <= 0 || !last_seq) return S_FALSE;
    const int64_t now = Now100ns();
    const int64_t hb = header_->producer_heartbeat_100ns;
    const bool alive = hb != 0 && now - hb <= stale_after_100ns;
    if (producer_alive) *producer_alive = alive;
    if (!alive) return S_FALSE;
    const int64_t latest = header_->latest;
    MemoryBarrier();
    if (latest <= 0 || latest == *last_seq) return S_FALSE;
    const uint32_t idx = static_cast<uint32_t>(latest % kSlotCount);
    SlotHeader meta;
    std::memcpy(&meta, const_cast<SlotHeader*>(&header_->slots[idx]), sizeof(meta));
    if (meta.seq_begin != latest || meta.seq_end != latest) return S_FALSE;
    const uint64_t expected = static_cast<uint64_t>(width) * height * 3 / 2;
    if (meta.width != width || meta.height != height || meta.stride != width || meta.data_bytes != expected ||
        expected > kMaxFrameBytes || meta.data_offset != SlotDataOffset(idx)) {
        return S_FALSE;
    }
    const auto* src = reinterpret_cast<const uint8_t*>(header_) + meta.data_offset;
    if (!dst_stride || dst_stride == width) {
        std::memcpy(dst, src, static_cast<size_t>(expected));
    } else {
        if (dst_stride < width) return E_INVALIDARG;
        for (int32_t r = 0; r < height + height / 2; ++r)
            std::memcpy(dst + static_cast<size_t>(r) * dst_stride, src + static_cast<size_t>(r) * width, width);
    }
    MemoryBarrier();
    if (header_->slots[idx].seq_begin != latest || header_->slots[idx].seq_end != latest) return S_FALSE;
    *last_seq = latest;
    if (out_meta) *out_meta = meta;
    return S_OK;
}

// ---------------- Producer ----------------
Producer::~Producer() { Close(); }

void Producer::SetChannel(const wchar_t* channel) {
    Close();
    wcsncpy_s(channel_, channel ? channel : L"", _TRUNCATE);
}

void Producer::Close() {
    if (header_) {
        UnmapViewOfFile(header_);
        header_ = nullptr;
    }
    if (mapping_) {
        CloseHandle(mapping_);
        mapping_ = nullptr;
    }
}

HRESULT Producer::EnsureOpen() {
    if (header_) {
        if (ValidateHeader(header_)) return S_OK;
        Close();
    }
    const int64_t now = Now100ns();
    if (last_attempt_ != 0 && now - last_attempt_ < 2'500'000) return S_FALSE;
    last_attempt_ = now;
    wchar_t name[160];
    const bool scoped = Scoped(channel_);
    for (int pass = scoped ? 0 : 1; pass < (scoped ? 1 : 2); ++pass) {
        if (!BuildObjectName(channel_, pass == 0, L"Map", name, ARRAYSIZE(name))) return E_INVALIDARG;
        HANDLE m = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, name);
        if (!m) continue;
        auto* h = static_cast<ChannelHeader*>(MapViewOfFile(m, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, static_cast<SIZE_T>(kMappingBytes)));
        if (!h) {
            CloseHandle(m);
            continue;
        }
        if (!ValidateHeader(h)) {
            UnmapViewOfFile(h);
            CloseHandle(m);
            continue;
        }
        // Single writer per channel: a live writer of another process keeps the channel (its heartbeat is newer
        // than 2 s). The claim is atomic so two processes opening at the same time can not both win.
        const LONG me = static_cast<LONG>(GetCurrentProcessId());
        const LONG owner = static_cast<LONG>(h->producer_pid);
        const bool owner_alive = owner != 0 && owner != me && now - h->producer_heartbeat_100ns < kOwnerStale100ns;
        if (owner_alive ||
            InterlockedCompareExchange(reinterpret_cast<volatile LONG*>(&h->producer_pid), me, owner) != owner) {
            owner_busy_ = true;
            UnmapViewOfFile(h);
            CloseHandle(m);
            return S_FALSE;
        }
        owner_busy_ = false;
        h->producer_heartbeat_100ns = now;
        mapping_ = m;
        header_ = h;
        next_seq_ = h->latest + 1;
        return S_OK;
    }
    return S_FALSE;
}

bool Producer::GetRequest(int32_t* width, int32_t* height, bool* active) {
    if (!header_) return false;
    // If the consumer stopped heart-beating for > 3 s treat it as inactive (crashed Frame Server).
    const bool fresh = Now100ns() - header_->consumer_heartbeat_100ns < 30'000'000;
    if (width) *width = header_->requested_width;
    if (height) *height = header_->requested_height;
    if (active) *active = fresh && header_->consumer_active != 0;
    return true;
}

bool Producer::OwnsHeader() const {
    return header_ && header_->producer_pid == static_cast<uint32_t>(GetCurrentProcessId());
}

void Producer::Heartbeat() {
    if (!header_) return;
    if (!OwnsHeader()) {
        // Another writer took the channel over (we were stalled > 2 s): stop writing, retry later.
        owner_busy_ = true;
        Close();
        return;
    }
    header_->producer_heartbeat_100ns = Now100ns();
}

HRESULT Producer::Write(const uint8_t* y, const uint8_t* uv, int32_t stride, int32_t width, int32_t height,
                        int64_t capture_100ns, int64_t frame_sequence, uint64_t origin_id, uint32_t flags) {
    if (!header_) return S_FALSE;
    if (!OwnsHeader()) {
        owner_busy_ = true;
        Close();
        return S_FALSE;
    }
    if (!y || !uv || width <= 0 || height <= 0 || (width & 1) || (height & 1) || stride < width) return E_INVALIDARG;
    const uint64_t bytes = static_cast<uint64_t>(width) * height * 3 / 2;
    if (width > kMaxWidth || height > kMaxHeight || bytes > kMaxFrameBytes) return E_INVALIDARG;
    if (next_seq_ <= header_->latest) next_seq_ = header_->latest + 1;
    const int64_t seq = next_seq_++;
    const uint32_t idx = static_cast<uint32_t>(seq % kSlotCount);
    SlotHeader* s = &header_->slots[idx];
    s->seq_begin = seq;
    MemoryBarrier();
    uint8_t* dst = reinterpret_cast<uint8_t*>(header_) + SlotDataOffset(idx);
    uint8_t* dst_uv = dst + static_cast<size_t>(width) * height;
    if (stride == width) {
        std::memcpy(dst, y, static_cast<size_t>(width) * height);
        std::memcpy(dst_uv, uv, static_cast<size_t>(width) * height / 2);
    } else {
        for (int32_t r = 0; r < height; ++r) std::memcpy(dst + static_cast<size_t>(r) * width, y + static_cast<size_t>(r) * stride, width);
        for (int32_t r = 0; r < height / 2; ++r) std::memcpy(dst_uv + static_cast<size_t>(r) * width, uv + static_cast<size_t>(r) * stride, width);
    }
    s->width = width;
    s->height = height;
    s->stride = width;
    s->fourcc = 0x3231564Eu; // NV12
    s->capture_100ns = capture_100ns;
    s->frame_sequence = frame_sequence;
    s->origin_id = origin_id;
    s->flags = flags;
    s->data_bytes = static_cast<uint32_t>(bytes);
    s->data_offset = SlotDataOffset(idx);
    MemoryBarrier();
    s->seq_end = seq;
    MemoryBarrier();
    header_->latest = seq;
    header_->producer_heartbeat_100ns = Now100ns();
    return S_OK;
}

} // namespace lcvcam
