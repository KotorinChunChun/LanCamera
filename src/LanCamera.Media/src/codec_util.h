// H.264 codec helpers (Annex-B parsing, worker thread, MFT helpers). Copyright (c) 2026 KotorinChunChun. MIT License.
#pragma once
#include "common.h"
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <wrl/client.h>
#include <condition_variable>
#include <deque>
#include <functional>
#include <map>
#include <mutex>
#include <unordered_map>
#include <string>
#include <thread>
#include <vector>

namespace lcm::codec {

using Microsoft::WRL::ComPtr;

// ---------------------------------------------------------------------------
// Diagnostics: set environment variable LCM_CODEC_TRACE=1 to print codec
// negotiation details to stderr (never frame contents).
// ---------------------------------------------------------------------------
bool TraceEnabled();
void Trace(const wchar_t* fmt, ...);

// ---------------------------------------------------------------------------
// Annex-B / NAL helpers
// ---------------------------------------------------------------------------
enum NalType : int {
    kNalSlice = 1,
    kNalIdr = 5,
    kNalSei = 6,
    kNalSps = 7,
    kNalPps = 8,
    kNalAud = 9,
};

struct NalUnit {
    const uint8_t* data = nullptr; // first byte = NAL header (start code excluded)
    size_t size = 0;
    int type = 0;
    int ref_idc = 0;
};

// Splits an Annex-B byte stream (3- or 4-byte start codes). Returns false when no
// start code is found at the beginning (garbage / not Annex-B).
bool SplitAnnexB(const uint8_t* data, size_t size, std::vector<NalUnit>& out);
bool HasNal(const std::vector<NalUnit>& nals, int type);

struct SpsInfo {
    int sps_id = -1;
    int profile_idc = 0;
    int log2_max_frame_num = 4;
    int separate_colour_plane = 0;
    int width = 0;
    int height = 0;
};
bool ParseSps(const NalUnit& nal, SpsInfo& out);
bool ParsePps(const NalUnit& nal, int& pps_id, int& sps_id);

// Detects gaps in frame_num (lost reference pictures) across access units.
// Feed every access unit in decode order. Not thread-safe.
class FrameNumTracker {
public:
    enum class Verdict { Ok, NeedsIdr, Gap, Unparsable };
    // Analyses one access unit (NAL list). Updates SPS/PPS tables from it.
    Verdict Feed(const std::vector<NalUnit>& nals);
    void Reset() { have_ref_ = false; }
private:
    std::map<int, SpsInfo> sps_;
    std::map<int, int> pps_to_sps_;
    bool have_ref_ = false;
    int prev_ref_frame_num_ = 0;
};

// ---------------------------------------------------------------------------
// Live-handle registry + call gate. Every API call enters through Enter(): it
// fails (MF_E_SHUTDOWN) for a handle that is closed or closing, otherwise the
// call is counted. Close() unregisters the handle and waits for the counted
// calls, so a set_bitrate racing close on another thread either completes
// before the object is destroyed or is refused - never touches freed memory.
// ---------------------------------------------------------------------------
class HandleRegistry {
public:
    void Add(const void* h) {
        std::lock_guard<std::mutex> lock(m_);
        live_[h] = 0;
    }
    bool Enter(const void* h) {
        std::lock_guard<std::mutex> lock(m_);
        auto it = live_.find(h);
        if (it == live_.end()) return false;
        ++it->second;
        return true;
    }
    void Leave(const void* h) {
        std::lock_guard<std::mutex> lock(m_);
        auto it = closing_.find(h);
        if (it != closing_.end()) {
            if (--it->second == 0) cv_.notify_all();
            return;
        }
        auto lit = live_.find(h);
        if (lit != live_.end()) --lit->second;
    }
    // Returns false if h is not a live handle (double close / garbage).
    bool Close(const void* h) {
        std::unique_lock<std::mutex> lock(m_);
        auto it = live_.find(h);
        if (it == live_.end()) return false;
        closing_[h] = it->second;
        live_.erase(it);
        cv_.wait(lock, [&] { return closing_[h] == 0; });
        closing_.erase(h);
        return true;
    }
    class Scope {
    public:
        Scope(HandleRegistry& r, const void* h) : r_(r), h_(h), ok_(r.Enter(h)) {}
        ~Scope() { if (ok_) r_.Leave(h_); }
        Scope(const Scope&) = delete;
        Scope& operator=(const Scope&) = delete;
        explicit operator bool() const { return ok_; }
    private:
        HandleRegistry& r_;
        const void* h_;
        bool ok_;
    };
private:
    std::mutex m_;
    std::condition_variable cv_;
    std::unordered_map<const void*, int> live_, closing_;
};

// ---------------------------------------------------------------------------
// Worker thread (MTA). All MFT calls of a codec happen on its worker.
// ---------------------------------------------------------------------------
class Worker {
public:
    Worker() = default;
    ~Worker() { Stop(); }
    Worker(const Worker&) = delete;
    Worker& operator=(const Worker&) = delete;

    void Start(const wchar_t* name);
    // Queues fn; returns false (and drops fn) once stopping.
    bool Post(std::function<void()> fn);
    // Runs fn on the worker and waits for its result.
    HRESULT Invoke(std::function<HRESULT()> fn);
    // Runs a final function (may be empty), discards the rest and joins.
    void Stop(std::function<void()> final_fn = nullptr);
    bool IsWorkerThread() const { return std::this_thread::get_id() == thread_.get_id(); }

private:
    void Run();
    std::thread thread_;
    std::mutex mutex_;
    std::condition_variable cv_;
    std::deque<std::function<void()>> queue_;
    bool stopping_ = false;
    std::function<void()> final_;
};

// ---------------------------------------------------------------------------
// MFT helpers
// ---------------------------------------------------------------------------
std::wstring ActivateName(IMFActivate* activate);
// Enumerates MFTs of category with the given input/output subtypes.
HRESULT EnumMfts(const GUID& category, UINT32 flags, const GUID& in_subtype, const GUID& out_subtype,
    std::vector<ComPtr<IMFActivate>>& out);
// Wraps an lcm frame (zero-copy, holds a reference) as an IMFSample.
HRESULT CreateSampleFromFrame(const Frame* frame, LONGLONG time, LONGLONG duration, IMFSample** out);
// Copies the contiguous bytes of a sample.
HRESULT CopySampleBytes(IMFSample* sample, std::vector<uint8_t>& out);
const wchar_t* HrName(HRESULT hr);

} // namespace lcm::codec
