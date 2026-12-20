// In-process test helpers for LanCamera.VirtualCamera.dll. Copyright (c) 2026 KotorinChunChun. MIT License.
#pragma once
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <wrl/client.h>
#include <atomic>
#include <condition_variable>
#include <deque>
#include <mutex>
#include <string>
#include <thread>
#include <vector>
#include "test_framework.h"
#include "vcam_diag.h"
#include "vcam_shm.h"

namespace vt {

using Microsoft::WRL::ComPtr;

struct Dll {
    HMODULE module = nullptr;
    HRESULT(STDAPICALLTYPE* get_class_object)(REFCLSID, REFIID, void**) = nullptr;
    HRESULT(STDAPICALLTYPE* can_unload_now)() = nullptr;
    HRESULT(STDAPICALLTYPE* register_server)() = nullptr;
    HRESULT(STDAPICALLTYPE* unregister_server)() = nullptr;
    PFN_LcmVcamSetChannelForTest set_channel = nullptr;
    PFN_LcmVcamRegisterForCurrentUserTest register_hkcu = nullptr;
    PFN_LcmVcamUnregisterForCurrentUserTest unregister_hkcu = nullptr;
    std::wstring path;
};
// Loads LanCamera.VirtualCamera.dll from the test exe directory (once).
Dll& GetDll();
const CLSID& SourceClsid();

// Unique shared-memory channel name for one test (so tests never see each other's
// sections nor the real "LanCamera" channel of a running app).
std::wstring NewChannel();

// Records every event of one generator on a background thread (blocking GetEvent).
class EventPump {
public:
    struct Rec {
        MediaEventType type;
        HRESULT status;
        ComPtr<IUnknown> unk;
        int64_t qpc_100ns; // lcvcam::Now100ns() at receipt
        int64_t mf_time;   // MFGetSystemTime() at receipt
    };
    explicit EventPump(IMFMediaEventGenerator* g);
    ~EventPump();
    EventPump(const EventPump&) = delete;
    EventPump& operator=(const EventPump&) = delete;
    // Waits for the next event of type t (other events are skipped but kept in History()).
    bool WaitFor(MediaEventType t, int timeout_ms, Rec* out = nullptr);
    // Waits for the next event of any type.
    bool Next(int timeout_ms, Rec* out);
    std::vector<MediaEventType> History();
    HRESULT FinalStatus(); // GetEvent result that ended the pump (MF_E_SHUTDOWN expected)
    bool Ended();

private:
    void Run();
    ComPtr<IMFMediaEventGenerator> gen_;
    std::mutex mutex_;
    std::condition_variable cv_;
    std::deque<Rec> queue_;
    std::vector<MediaEventType> history_;
    HRESULT final_ = S_OK;
    bool ended_ = false;
    std::thread thread_;
};

struct SampleInfo {
    ComPtr<IMFSample> sample;
    int64_t time = 0;
    int64_t duration = 0;
    uint32_t kind = 0xFFFFFFFFu;
    uint64_t frame_sequence = 0;
    uint64_t capture_100ns = 0;
    bool discontinuity = false;
    int64_t received_qpc = 0;
    int64_t received_mf = 0;
};

// Source + stream with event pumps. Shut down in the destructor.
class Harness {
public:
    Harness();
    ~Harness();
    Harness(const Harness&) = delete;
    Harness& operator=(const Harness&) = delete;
    // Creates a fresh source on a new channel (via DllGetClassObject -> IMFActivate).
    HRESULT Create(const std::wstring& test_channel = {});
    // Selects media type index (0 = 1080p, 1 = 720p) and starts; waits for the start events.
    HRESULT Start(DWORD type_index);
    HRESULT Stop();
    // RequestSample + wait for its MEMediaSample.
    bool GetSample(SampleInfo* out, int timeout_ms = 1000);
    HRESULT Request();
    bool WaitSample(SampleInfo* out, int timeout_ms = 1000);
    void Shutdown();
    lcmvcam::Stats Stats();

    std::wstring channel;
    ComPtr<IMFActivate> activate;
    ComPtr<IMFMediaSourceEx> source;
    ComPtr<IMFMediaStream> stream;
    EventPump* source_events = nullptr;
    EventPump* stream_events = nullptr;
};

// Copies the NV12 image of a sample into a tightly packed vector; returns false on
// unexpected buffer layout or size.
bool ReadNv12(IMFSample* sample, int32_t width, int32_t height, std::vector<uint8_t>* out);

// Writes uniform-ish frames with the given luma (UV = 128) at width x height.
struct FrameWriter {
    explicit FrameWriter(const std::wstring& channel);
    bool Open(int timeout_ms = 2000);
    HRESULT WriteUniform(int32_t w, int32_t h, uint8_t y, int64_t seq);
    HRESULT WritePattern(int32_t w, int32_t h, int64_t seq);
    lcvcam::Producer producer;
    std::vector<uint8_t> buf;
};
// Deterministic pattern used by WritePattern.
inline uint8_t PatternY(int64_t seq, int32_t r, int32_t c) { return static_cast<uint8_t>(16 + ((r * 3 + c + seq * 5) % 220)); }
inline uint8_t PatternUV(int64_t seq, int32_t r, int32_t c) { return static_cast<uint8_t>(16 + ((r + c * 7 + seq) % 224)); }

// Background producer thread writing frames at ~30 fps.
class ProducerThread {
public:
    ProducerThread(const std::wstring& channel, int32_t w, int32_t h, bool pattern, int64_t seq_base = 0);
    ~ProducerThread();
    void Stop();
    int64_t Written() const { return written_.load(); }
    // Luma used for frame seq (uniform mode).
    static uint8_t LumaFor(int64_t seq) { return static_cast<uint8_t>(30 + (seq * 13) % 190); }
    bool Opened() const { return opened_.load(); }

private:
    std::atomic<bool> stop_{false};
    std::atomic<int64_t> written_{0};
    std::atomic<bool> opened_{false};
    std::thread thread_;
};

double Mean(const uint8_t* p, size_t n);
double Percentile(std::vector<double> v, double p);
bool IsElevated();

} // namespace vt
