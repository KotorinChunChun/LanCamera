// LanCamera virtual camera: Media Foundation media source and stream.
// Copyright (c) 2026 KotorinChunChun. MIT License.
//
// Runs inside the Windows Camera Frame Server (LocalService, session 0). It never
// opens a camera, never talks to the network and has no editing state: it only
// turns the newest frame of the shared-memory channel into a 30 fps NV12 stream.
#pragma once
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <ks.h>
#include <ksproxy.h>
#include <wrl/client.h>
#include <wrl/implements.h>
#include <atomic>
#include <deque>
#include <mutex>
#include <thread>
#include <vector>
#include "frame_provider.h"
#include "module.h"
#include "vcam_diag.h"

namespace lcmvcam {

using Microsoft::WRL::ComPtr;
namespace wrl = Microsoft::WRL;

constexpr DWORD kStreamId = 0;
constexpr DWORD kAllocatorPoolSize = 8;

struct OutputFormat {
    int32_t width;
    int32_t height;
};
// Offered media types, in order (index 0 = default).
constexpr OutputFormat kOutputFormats[] = {{1920, 1080}, {1280, 720}};

HRESULT CreateOutputMediaType(int32_t width, int32_t height, IMFMediaType** out);
// Validates a type chosen by the client; returns its size.
HRESULT ValidateOutputMediaType(IMFMediaType* type, int32_t* width, int32_t* height);

class MediaStream final
    : public wrl::RuntimeClass<wrl::RuntimeClassFlags<wrl::ClassicCom>,
                               wrl::ChainInterfaces<IMFMediaStream2, IMFMediaStream, IMFMediaEventGenerator>, IKsControl>,
      private ModuleObject {
public:
    MediaStream() = default;
    ~MediaStream() override;
    HRESULT RuntimeClassInitialize(IMFMediaSource* parent, IMFStreamDescriptor* sd, const std::wstring& channel);

    // Called by the source (serialised by the source lock).
    HRESULT StartStream(IMFMediaType* type);
    HRESULT StopStream(bool send_event);
    void ShutdownStream();
    HRESULT SetAllocator(IUnknown* allocator);
    void GetStats(Stats* out);
    bool IsRunning();

    // IMFMediaEventGenerator
    IFACEMETHODIMP GetEvent(DWORD flags, IMFMediaEvent** event) override;
    IFACEMETHODIMP BeginGetEvent(IMFAsyncCallback* callback, IUnknown* state) override;
    IFACEMETHODIMP EndGetEvent(IMFAsyncResult* result, IMFMediaEvent** event) override;
    IFACEMETHODIMP QueueEvent(MediaEventType met, REFGUID ext, HRESULT status, const PROPVARIANT* pv) override;
    // IMFMediaStream
    IFACEMETHODIMP GetMediaSource(IMFMediaSource** source) override;
    IFACEMETHODIMP GetStreamDescriptor(IMFStreamDescriptor** sd) override;
    IFACEMETHODIMP RequestSample(IUnknown* token) override;
    // IMFMediaStream2
    IFACEMETHODIMP SetStreamState(MF_STREAM_STATE state) override;
    IFACEMETHODIMP GetStreamState(MF_STREAM_STATE* state) override;
    // IKsControl (no KS properties are supported)
    IFACEMETHODIMP KsProperty(PKSPROPERTY, ULONG, LPVOID, ULONG, ULONG* returned) override;
    IFACEMETHODIMP KsMethod(PKSMETHOD, ULONG, LPVOID, ULONG, ULONG* returned) override;
    IFACEMETHODIMP KsEvent(PKSEVENT, ULONG, LPVOID, ULONG, ULONG* returned) override;

private:
    struct Pending {
        ComPtr<IUnknown> token;
    };
    HRESULT StartLocked(int32_t width, int32_t height, IMFMediaType* type);
    void StopWorker();
    void WorkerMain(uint64_t generation, HANDLE stop_event);
    HRESULT AllocateSample(IMFSample** out);
    HRESULT FillSample(IMFSample* sample, const TickImage& img);
    void InitAllocators(IMFMediaType* type);

    std::mutex control_;  // serialises start/stop/shutdown (held while joining the worker)
    std::mutex mutex_;    // protects the fields below (never held while joining)
    bool shutdown_ = false;
    MF_STREAM_STATE state_ = MF_STREAM_STATE_STOPPED;
    uint64_t generation_ = 0;
    ComPtr<IMFMediaEventQueue> queue_;
    ComPtr<IMFMediaSource> parent_;
    ComPtr<IMFStreamDescriptor> sd_;
    ComPtr<IMFMediaType> current_type_;
    std::deque<Pending> pending_;
    HANDLE request_event_ = nullptr; // auto-reset: new request queued
    std::thread worker_;
    HANDLE worker_stop_ = nullptr;
    int32_t width_ = 0;
    int32_t height_ = 0;
    int64_t t0_ = 0;            // MFGetSystemTime at start: tick n has sample time t0 + n * duration
    int64_t last_tick_ = -1;    // last tick index delivered
    bool discontinuity_ = true;
    int consecutive_failures_ = 0;

    // Allocators (used only by the worker while running; changed only while stopped).
    ComPtr<IMFVideoSampleAllocatorEx> provided_allocator_;
    bool provided_ready_ = false;
    ComPtr<IMFVideoSampleAllocatorEx> own_allocator_;
    bool own_ready_ = false;
    // Identities (never dereferenced) of the pool samples created so far: the pool
    // creates samples lazily, so "no free sample" only means exhausted once all
    // kAllocatorPoolSize samples exist.
    std::vector<IMFSample*> provided_seen_;
    std::vector<IMFSample*> own_seen_;

    FrameProvider provider_; // guarded by provider_mutex_
    std::mutex provider_mutex_;

    std::atomic<int32_t> last_error_{0};
    std::atomic<uint64_t> delivered_{0}, new_frames_{0}, repeats_{0}, placeholders_{0}, skipped_{0}, fallbacks_{0}, requests_{0};
};

class MediaSource final
    : public wrl::RuntimeClass<wrl::RuntimeClassFlags<wrl::ClassicCom>,
                               wrl::ChainInterfaces<IMFMediaSourceEx, IMFMediaSource, IMFMediaEventGenerator>,
                               IMFGetService, IKsControl, IMFSampleAllocatorControl, ILcmVcamDiagnostics>,
      private ModuleObject {
public:
    MediaSource() = default;
    ~MediaSource() override;
    HRESULT RuntimeClassInitialize(const std::wstring& channel);

    // IMFMediaEventGenerator
    IFACEMETHODIMP GetEvent(DWORD flags, IMFMediaEvent** event) override;
    IFACEMETHODIMP BeginGetEvent(IMFAsyncCallback* callback, IUnknown* state) override;
    IFACEMETHODIMP EndGetEvent(IMFAsyncResult* result, IMFMediaEvent** event) override;
    IFACEMETHODIMP QueueEvent(MediaEventType met, REFGUID ext, HRESULT status, const PROPVARIANT* pv) override;
    // IMFMediaSource
    IFACEMETHODIMP GetCharacteristics(DWORD* characteristics) override;
    IFACEMETHODIMP CreatePresentationDescriptor(IMFPresentationDescriptor** pd) override;
    IFACEMETHODIMP Start(IMFPresentationDescriptor* pd, const GUID* time_format, const PROPVARIANT* start) override;
    IFACEMETHODIMP Stop() override;
    IFACEMETHODIMP Pause() override;
    IFACEMETHODIMP Shutdown() override;
    // IMFMediaSourceEx
    IFACEMETHODIMP GetSourceAttributes(IMFAttributes** attributes) override;
    IFACEMETHODIMP GetStreamAttributes(DWORD stream_id, IMFAttributes** attributes) override;
    IFACEMETHODIMP SetD3DManager(IUnknown* manager) override;
    // IMFGetService
    IFACEMETHODIMP GetService(REFGUID service, REFIID riid, LPVOID* object) override;
    // IKsControl
    IFACEMETHODIMP KsProperty(PKSPROPERTY, ULONG, LPVOID, ULONG, ULONG* returned) override;
    IFACEMETHODIMP KsMethod(PKSMETHOD, ULONG, LPVOID, ULONG, ULONG* returned) override;
    IFACEMETHODIMP KsEvent(PKSEVENT, ULONG, LPVOID, ULONG, ULONG* returned) override;
    // IMFSampleAllocatorControl
    IFACEMETHODIMP SetDefaultAllocator(DWORD stream_id, IUnknown* allocator) override;
    IFACEMETHODIMP GetAllocatorUsage(DWORD stream_id, DWORD* input_stream_id, MFSampleAllocatorUsage* usage) override;
    // ILcmVcamDiagnostics
    IFACEMETHODIMP GetStats(Stats* out) override;

private:
    std::mutex mutex_;
    bool shutdown_ = false;
    bool started_ = false;
    bool stream_announced_ = false; // MENewStream already sent once
    bool mf_started_ = false;
    ComPtr<IMFMediaEventQueue> queue_;
    ComPtr<IMFPresentationDescriptor> pd_;
    ComPtr<IMFStreamDescriptor> sd_;
    ComPtr<IMFAttributes> source_attributes_;
    ComPtr<IMFAttributes> stream_attributes_;
    ComPtr<IUnknown> d3d_manager_;
    ComPtr<MediaStream> stream_;
};

} // namespace lcmvcam
