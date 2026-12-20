// In-process tests of the LanCamera virtual camera media source. Copyright (c) 2026 KotorinChunChun. MIT License.
#include "vcam_test_util.h"
#include "lancamera_media.h"
#include "lancamera_vcam_ids.h"
#include "vcam_logon.h"
#include <ks.h>
#include <ksproxy.h>
#include <ksmedia.h>
#include <memory>
#include <algorithm>
#include <cmath>
#include <string>

using namespace vt;
using lcmvcam::kSampleNewFrame;
using lcmvcam::kSamplePlaceholder;
using lcmvcam::kSampleRepeat;

LCM_TEST("vcam.logon_isolation") {
    wchar_t sid[48]{};
    LCM_CHECK_HR(lcvcam::GetLogon(sid));
    LCM_CHECK(lcvcam::IsLogonSid(sid));
    LCM_CHECK(!lcvcam::IsLogonSid(L"S-1-5-4"));
    LCM_CHECK(!lcvcam::IsLogonSid(L"S-1-5-5-1-2)"));
    const auto scoped = std::wstring(lcvcam::kPrefix) + sid;
    lcm_vcam_writer* w = nullptr;
    LCM_CHECK(lcm_vcam_writer_create(scoped.c_str(), &w) == E_ACCESSDENIED);
    LCM_CHECK(w == nullptr);
    lcvcam::Consumer isolated;
    LCM_CHECK(isolated.Create(scoped.c_str(), true) == E_ACCESSDENIED);
    Dll& dll = GetDll();
    LCM_CHECK_HR(dll.set_channel(nullptr));
    ComPtr<IClassFactory> factory;
    LCM_CHECK_HR(dll.get_class_object(SourceClsid(), IID_PPV_ARGS(&factory)));
    ComPtr<IMFActivate> activation;
    LCM_CHECK_HR(factory->CreateInstance(nullptr, IID_PPV_ARGS(&activation)));
    ComPtr<IMFMediaSource> source;
    LCM_CHECK(activation->ActivateObject(IID_PPV_ARGS(&source)) == E_ACCESSDENIED);
    LCM_CHECK_HR(activation->SetString(lcvcam::kLogonAttribute, L"S-1-5-4"));
    LCM_CHECK(activation->ActivateObject(IID_PPV_ARGS(&source)) == E_ACCESSDENIED);
    LCM_CHECK_HR(dll.set_channel(NewChannel().c_str()));
}

namespace {

constexpr int64_t kDur = 333333;

// Placeholder: dark grey (Y=57) border, bright text in the centre, neutral chroma.
bool CheckPlaceholder(const std::vector<uint8_t>& img, int32_t w, int32_t h, char* why, size_t why_n) {
    const uint8_t* y = img.data();
    // Top band (no text): uniform background.
    uint64_t sum = 0;
    int maxv = 0;
    const int32_t band = h / 10;
    for (int32_t r = 0; r < band; ++r)
        for (int32_t c = 0; c < w; ++c) {
            const int v = y[static_cast<size_t>(r) * w + c];
            sum += static_cast<uint64_t>(v);
            maxv = std::max(maxv, v);
        }
    const double mean = static_cast<double>(sum) / (static_cast<double>(band) * w);
    if (std::fabs(mean - 57.0) > 1.5 || maxv > 60) {
        snprintf(why, why_n, "border mean=%.2f max=%d", mean, maxv);
        return false;
    }
    // Centre box: text pixels.
    size_t bright = 0, total = 0;
    for (int32_t r = h * 2 / 5; r < h * 3 / 5; ++r)
        for (int32_t c = w / 5; c < w * 4 / 5; ++c) {
            ++total;
            if (y[static_cast<size_t>(r) * w + c] > 150) ++bright;
        }
    const double ratio = static_cast<double>(bright) / static_cast<double>(total);
    if (ratio < 0.005 || ratio > 0.5) {
        snprintf(why, why_n, "centre bright ratio=%.4f", ratio);
        return false;
    }
    const double uv = Mean(img.data() + static_cast<size_t>(w) * h, static_cast<size_t>(w) * h / 2);
    if (std::fabs(uv - 128.0) > 2.0) {
        snprintf(why, why_n, "uv mean=%.2f", uv);
        return false;
    }
    return true;
}

bool UniformLuma(const std::vector<uint8_t>& img, int32_t w, int32_t h, uint8_t expect) {
    const size_t n = static_cast<size_t>(w) * h;
    for (size_t i = 0; i < n; i += 7)
        if (img[i] != expect) return false;
    for (size_t i = n; i < n * 3 / 2; i += 7)
        if (img[i] != 128) return false;
    return true;
}

// Waits until the producer thread opened the channel and wrote something.
bool WaitProducer(const ProducerThread& p, int timeout_ms = 3000) {
    const ULONGLONG end = GetTickCount64() + static_cast<ULONGLONG>(timeout_ms);
    while (GetTickCount64() < end) {
        if (p.Written() > 0) return true;
        Sleep(5);
    }
    return false;
}

// Gets samples until one of `kind` appears (or timeout); returns it.
bool SampleUntil(Harness& h, uint32_t kind, int timeout_ms, SampleInfo* out) {
    const ULONGLONG end = GetTickCount64() + static_cast<ULONGLONG>(timeout_ms);
    while (GetTickCount64() < end) {
        SampleInfo s;
        if (!h.GetSample(&s)) return false;
        if (s.kind == kind) {
            *out = std::move(s);
            return true;
        }
    }
    return false;
}

struct Mapping {
    HANDLE m = nullptr;
    lcvcam::ChannelHeader* h = nullptr;
    ~Mapping() {
        if (h) UnmapViewOfFile(h);
        if (m) CloseHandle(m);
    }
    bool Open(const std::wstring& channel, bool global) {
        wchar_t name[160];
        if (!lcvcam::BuildObjectName(channel.c_str(), global, L"Map", name, ARRAYSIZE(name))) return false;
        m = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, name);
        if (!m) return false;
        h = static_cast<lcvcam::ChannelHeader*>(MapViewOfFile(m, FILE_MAP_ALL_ACCESS, 0, 0, static_cast<SIZE_T>(lcvcam::kMappingBytes)));
        return h != nullptr;
    }
};

} // namespace

// ---------------------------------------------------------------------------
LCM_TEST("vcam.interfaces_and_attributes") {
    Harness h;
    LCM_CHECK_HR(h.Create());
    ComPtr<IUnknown> unk;
    LCM_CHECK_HR(h.source.As(&unk));
    ComPtr<IMFMediaSource> ms;
    ComPtr<IMFMediaEventGenerator> eg;
    ComPtr<IMFGetService> gs;
    ComPtr<IKsControl> ks;
    ComPtr<IMFSampleAllocatorControl> ac;
    LCM_CHECK_HR(unk.As(&ms));
    LCM_CHECK_HR(unk.As(&eg));
    LCM_CHECK_HR(unk.As(&gs));
    LCM_CHECK_HR(unk.As(&ks));
    LCM_CHECK_HR(unk.As(&ac));
    DWORD ch = 0;
    LCM_CHECK_HR(h.source->GetCharacteristics(&ch));
    LCM_CHECK(ch == MFMEDIASOURCE_IS_LIVE);
    KSPROPERTY prop{};
    ULONG ret = 1;
    LCM_CHECK(ks->KsProperty(&prop, sizeof(prop), nullptr, 0, &ret) == HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND));
    LCM_CHECK(ks->KsMethod(reinterpret_cast<PKSMETHOD>(&prop), sizeof(prop), nullptr, 0, &ret) == HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND));
    LCM_CHECK(ks->KsEvent(nullptr, 0, nullptr, 0, &ret) == HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND));
    ComPtr<IUnknown> svc;
    LCM_CHECK(gs->GetService(GUID_NULL, IID_PPV_ARGS(&svc)) == MF_E_UNSUPPORTED_SERVICE);
    DWORD in_id = 99;
    MFSampleAllocatorUsage usage{};
    LCM_CHECK_HR(ac->GetAllocatorUsage(0, &in_id, &usage));
    LCM_CHECK(in_id == 0 && usage == MFSampleAllocatorUsage_UsesProvidedAllocator);
    LCM_CHECK(ac->GetAllocatorUsage(1, &in_id, &usage) == MF_E_INVALIDSTREAMNUMBER);

    ComPtr<IMFAttributes> sa;
    LCM_CHECK_HR(h.source->GetStreamAttributes(0, &sa));
    GUID cat{};
    LCM_CHECK_HR(sa->GetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, &cat));
    LCM_CHECK(cat == PINNAME_VIDEO_CAPTURE);
    LCM_CHECK(MFGetAttributeUINT32(sa.Get(), MF_DEVICESTREAM_STREAM_ID, 99) == 0);
    LCM_CHECK(MFGetAttributeUINT32(sa.Get(), MF_DEVICESTREAM_FRAMESERVER_SHARED, 0) == 1);
    ComPtr<IMFAttributes> bad;
    LCM_CHECK(h.source->GetStreamAttributes(1, &bad) == MF_E_INVALIDSTREAMNUMBER);
    ComPtr<IMFAttributes> src_attr;
    LCM_CHECK_HR(h.source->GetSourceAttributes(&src_attr));
    LCM_CHECK_HR(h.source->SetD3DManager(nullptr));

    ComPtr<IMFPresentationDescriptor> pd;
    LCM_CHECK_HR(h.source->CreatePresentationDescriptor(&pd));
    DWORD count = 0;
    LCM_CHECK_HR(pd->GetStreamDescriptorCount(&count));
    LCM_CHECK(count == 1);
    BOOL sel = FALSE;
    ComPtr<IMFStreamDescriptor> sd;
    LCM_CHECK_HR(pd->GetStreamDescriptorByIndex(0, &sel, &sd));
    LCM_CHECK(sel);
    GUID sd_cat{};
    LCM_CHECK_HR(sd->GetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, &sd_cat));
    LCM_CHECK(sd_cat == PINNAME_VIDEO_CAPTURE);
    ComPtr<IMFMediaTypeHandler> th;
    LCM_CHECK_HR(sd->GetMediaTypeHandler(&th));
    DWORD types = 0;
    LCM_CHECK_HR(th->GetMediaTypeCount(&types));
    LCM_CHECK(types == 2);
    const UINT32 sizes[2][2] = {{1920, 1080}, {1280, 720}};
    for (DWORD i = 0; i < 2; ++i) {
        ComPtr<IMFMediaType> t;
        LCM_CHECK_HR(th->GetMediaTypeByIndex(i, &t));
        GUID sub{};
        LCM_CHECK_HR(t->GetGUID(MF_MT_SUBTYPE, &sub));
        LCM_CHECK(sub == MFVideoFormat_NV12);
        UINT32 w = 0, hh = 0, num = 0, den = 0;
        LCM_CHECK_HR(MFGetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, &w, &hh));
        LCM_CHECK(w == sizes[i][0] && hh == sizes[i][1]);
        LCM_CHECK_HR(MFGetAttributeRatio(t.Get(), MF_MT_FRAME_RATE, &num, &den));
        LCM_CHECK(num == 30 && den == 1);
        LCM_CHECK(MFGetAttributeUINT32(t.Get(), MF_MT_DEFAULT_STRIDE, 0) == w);
        LCM_CHECK(MFGetAttributeUINT32(t.Get(), MF_MT_SAMPLE_SIZE, 0) == w * hh * 3 / 2);
    }
    ComPtr<IMFMediaType> cur;
    LCM_CHECK_HR(th->GetCurrentMediaType(&cur));
    UINT32 cw = 0, chh = 0;
    LCM_CHECK_HR(MFGetAttributeSize(cur.Get(), MF_MT_FRAME_SIZE, &cw, &chh));
    LCM_CHECK(cw == 1920 && chh == 1080); // default 1080p30
    LCM_CHECK(h.Stats().shm_open == 1);
}

LCM_TEST("vcam.placeholder_without_producer") {
    Harness h;
    LCM_CHECK_HR(h.Create());
    LCM_CHECK_HR(h.Start(0));
    // Collect first (analysis is slow in Debug and must not disturb the pacing).
    std::vector<SampleInfo> ss;
    for (int i = 0; i < 15; ++i) {
        SampleInfo s;
        LCM_CHECK_MSG(h.GetSample(&s), "sample %d err=0x%08X delivered=%llu req=%llu fb=%llu", i, static_cast<unsigned>(h.Stats().last_error), h.Stats().delivered, h.Stats().requests, h.Stats().allocator_fallbacks);
        ss.push_back(std::move(s));
    }
    std::vector<uint8_t> img;
    char why[128] = {};
    for (size_t i = 0; i < ss.size(); ++i) {
        LCM_CHECK_MSG(ss[i].kind == kSamplePlaceholder, "i=%zu kind=%u", i, ss[i].kind);
        LCM_CHECK(ss[i].duration == kDur);
        LCM_CHECK(ss[i].discontinuity == (i == 0));
        if (i > 0) LCM_CHECK_MSG(ss[i].time - ss[i - 1].time == kDur, "i=%zu delta=%lld", i, ss[i].time - ss[i - 1].time);
        LCM_CHECK(ReadNv12(ss[i].sample.Get(), 1920, 1080, &img));
        if (i < 3) LCM_CHECK_MSG(CheckPlaceholder(img, 1920, 1080, why, sizeof(why)), "%s", why);
    }
    LCM_METRIC("vcam.placeholder.y_mean", Mean(img.data(), 1920u * 1080u), "Y");
    const auto st = h.Stats();
    LCM_CHECK(st.placeholders >= 15 && st.new_frames == 0 && st.width == 1920 && st.height == 1080);
    LCM_METRIC("vcam.shm_global", st.shm_global, "bool");
}

LCM_TEST("vcam.producer_frames_reach_samples") {
    Harness h;
    LCM_CHECK_HR(h.Create());
    LCM_CHECK_HR(h.Start(0));
    ProducerThread p(h.channel, 1920, 1080, false);
    LCM_CHECK(WaitProducer(p));
    SampleInfo first;
    LCM_CHECK(SampleUntil(h, kSampleNewFrame, 2000, &first));
    std::vector<SampleInfo> ss;
    for (int i = 0; i < 90; ++i) {
        SampleInfo s;
        LCM_CHECK(h.GetSample(&s));
        ss.push_back(std::move(s));
    }
    p.Stop();
    std::vector<double> lat;
    std::vector<uint8_t> img;
    int news = 0, repeats = 0;
    uint64_t prev_seq = 0;
    for (auto& s : ss) {
        LCM_CHECK_MSG(s.kind == kSampleNewFrame || s.kind == kSampleRepeat, "kind=%u", s.kind);
        LCM_CHECK(s.frame_sequence >= prev_seq);
        prev_seq = s.frame_sequence;
        LCM_CHECK(ReadNv12(s.sample.Get(), 1920, 1080, &img));
        const uint8_t expect = ProducerThread::LumaFor(static_cast<int64_t>(s.frame_sequence));
        LCM_CHECK_MSG(UniformLuma(img, 1920, 1080, expect), "seq=%llu expect=%u got=%u", s.frame_sequence, expect, img[0]);
        if (s.kind == kSampleNewFrame) {
            ++news;
            lat.push_back(static_cast<double>(s.received_qpc - static_cast<int64_t>(s.capture_100ns)) / 10000.0);
        } else {
            ++repeats;
        }
    }
    LCM_METRIC("vcam.write_to_sample.median", Percentile(lat, 0.5), "ms");
    LCM_METRIC("vcam.write_to_sample.p95", Percentile(lat, 0.95), "ms");
    LCM_METRIC("vcam.write_to_sample.max", Percentile(lat, 1.0), "ms");
    LCM_METRIC("vcam.new_frames", news, "of 90");
    LCM_METRIC("vcam.repeats", repeats, "of 90");
    LCM_CHECK_MSG(news >= 70, "new frames %d", news); // producer and consumer both ~30 fps
    LCM_CHECK(Percentile(lat, 0.5) < 50.0);
}

// Cross-process end-to-end check. Never select the installed camera or write registration.
void CheckPeerSamples() {
    wchar_t channel[96]{};
    DWORD n = GetEnvironmentVariableW(L"LCM_PEER_CHANNEL", channel, ARRAYSIZE(channel));
    LCM_CHECK(n > 0 && n < ARRAYSIZE(channel));
    wchar_t tag[12]{};
    n = GetEnvironmentVariableW(L"LCM_PEER_TAG", tag, ARRAYSIZE(tag));
    LCM_CHECK(n > 0 && n < ARRAYSIZE(tag));
    const auto expected = wcstoul(tag, nullptr, 10);
    LCM_CHECK(expected > 0 && expected <= 65535);
    Harness h;
    LCM_CHECK_HR(h.Create(channel));
    LCM_CHECK_HR(h.Start(0));
    lcm_frame* frame = nullptr;
    LCM_CHECK_HR(lcm_frame_alloc(1920, 1080, &frame));
    std::unique_ptr<lcm_frame, decltype(&lcm_frame_release)> owned(frame, &lcm_frame_release);
    lcm_frame_info data{};
    LCM_CHECK_HR(lcm_frame_get_info(frame, &data));
    std::vector<uint8_t> image;
    int fresh = 0;
    int64_t last = -1;
    for (int i = 0; i < 150 && fresh < 20; ++i) {
        SampleInfo s;
        LCM_CHECK(h.GetSample(&s));
        if (s.kind != kSampleNewFrame) continue;
        LCM_CHECK(ReadNv12(s.sample.Get(), 1920, 1080, &image));
        LCM_CHECK(image.size() >= 1920u * 1080u);
        for (int y = 0; y < 1080; ++y)
            std::copy_n(image.data() + y * 1920, 1920, data.y + y * data.stride);
        lcm_meter_result m{};
        LCM_CHECK_HR(lcm_meter_read(frame, nullptr, &m));
        if (!m.valid) continue;
        LCM_CHECK(m.source_tag == expected);
        if (m.sequence > last) { ++fresh; last = m.sequence; }
    }
    LCM_METRIC("peer.fresh", fresh, "frames");
    LCM_CHECK(fresh == 20);
}

LCM_TEST("vcam.frame_content_exact") {
    Harness h;
    LCM_CHECK_HR(h.Create());
    LCM_CHECK_HR(h.Start(0));
    FrameWriter fw(h.channel);
    LCM_CHECK(fw.Open());
    LCM_CHECK_HR(fw.WritePattern(1920, 1080, 7));
    SampleInfo s;
    LCM_CHECK(SampleUntil(h, kSampleNewFrame, 1000, &s));
    LCM_CHECK(s.frame_sequence == 7);
    std::vector<uint8_t> img;
    LCM_CHECK(ReadNv12(s.sample.Get(), 1920, 1080, &img));
    LCM_CHECK(img == fw.buf);
    fw.producer.Heartbeat();
    SampleInfo r;
    LCM_CHECK(h.GetSample(&r));
    LCM_CHECK(r.kind == kSampleRepeat && r.frame_sequence == 7);
    LCM_CHECK(ReadNv12(r.sample.Get(), 1920, 1080, &img));
    LCM_CHECK(img == fw.buf);
}

LCM_TEST("vcam.producer_stop_returns_placeholder") {
    Harness h;
    LCM_CHECK_HR(h.Create());
    LCM_CHECK_HR(h.Start(0));
    auto p = std::make_unique<ProducerThread>(h.channel, 1920, 1080, false);
    LCM_CHECK(WaitProducer(*p));
    SampleInfo s;
    LCM_CHECK(SampleUntil(h, kSampleNewFrame, 2000, &s));
    for (int i = 0; i < 20; ++i) LCM_CHECK(h.GetSample(&s));
    p->Stop();
    const int64_t t_stop = lcvcam::Now100ns(); // last heartbeat is <= this
    int64_t first_ph = 0;
    int non_ph_after = 0;
    std::vector<uint8_t> img;
    while (lcvcam::Now100ns() - t_stop < 15'000'000) {
        LCM_CHECK(h.GetSample(&s));
        if (s.kind == kSamplePlaceholder) {
            if (!first_ph) {
                first_ph = s.received_qpc;
                char why[128] = {};
                LCM_CHECK(ReadNv12(s.sample.Get(), 1920, 1080, &img));
                LCM_CHECK_MSG(CheckPlaceholder(img, 1920, 1080, why, sizeof(why)), "%s", why);
            }
        } else if (first_ph) {
            ++non_ph_after; // the old image must never come back
        }
    }
    LCM_CHECK(first_ph != 0);
    const double ms = static_cast<double>(first_ph - t_stop) / 10000.0;
    LCM_METRIC("vcam.stop_to_placeholder", ms, "ms");
    LCM_CHECK_MSG(ms <= 600.0, "placeholder after %.1f ms", ms); // 500 ms heartbeat + < 3 ticks
    LCM_CHECK_MSG(ms >= 300.0, "placeholder too early %.1f ms", ms);
    LCM_CHECK(non_ph_after == 0);
    // Resume: real frames of the new producer only.
    const int64_t t_resume = lcvcam::Now100ns();
    p = std::make_unique<ProducerThread>(h.channel, 1920, 1080, false, 100000);
    LCM_CHECK(SampleUntil(h, kSampleNewFrame, 2000, &s));
    const double resume_ms = static_cast<double>(s.received_qpc - t_resume) / 10000.0;
    LCM_METRIC("vcam.resume_to_frame", resume_ms, "ms");
    LCM_CHECK(s.frame_sequence > 100000);
    for (int i = 0; i < 10; ++i) {
        LCM_CHECK(h.GetSample(&s));
        LCM_CHECK(s.kind != kSamplePlaceholder && s.frame_sequence > 100000);
    }
}

LCM_TEST("vcam.heartbeat_without_frames_goes_placeholder") {
    Harness h;
    LCM_CHECK_HR(h.Create());
    LCM_CHECK_HR(h.Start(0));
    FrameWriter fw(h.channel);
    LCM_CHECK(fw.Open());
    LCM_CHECK_HR(fw.WriteUniform(1920, 1080, 77, 1));
    const int64_t t_write = lcvcam::Now100ns();
    SampleInfo s;
    LCM_CHECK(SampleUntil(h, kSampleNewFrame, 1000, &s));
    int64_t first_ph = 0;
    int repeats = 0;
    while (lcvcam::Now100ns() - t_write < 16'000'000) {
        fw.producer.Heartbeat(); // alive, but no new frames
        LCM_CHECK(h.GetSample(&s));
        if (s.kind == kSampleRepeat) {
            LCM_CHECK(!first_ph);
            ++repeats;
        } else if (s.kind == kSamplePlaceholder && !first_ph) {
            first_ph = s.received_qpc;
        }
    }
    LCM_CHECK(first_ph != 0 && repeats > 10);
    const double ms = static_cast<double>(first_ph - t_write) / 10000.0;
    LCM_METRIC("vcam.frozen_to_placeholder", ms, "ms");
    LCM_CHECK_MSG(ms >= 900.0 && ms <= 1200.0, "%.1f ms", ms);
}

LCM_TEST("vcam.select_720p") {
    Harness h;
    LCM_CHECK_HR(h.Create());
    FrameWriter fw(h.channel);
    LCM_CHECK(fw.Open());
    int32_t w = 0, hh = 0;
    bool active = true;
    LCM_CHECK(fw.producer.GetRequest(&w, &hh, &active));
    LCM_CHECK(!active);
    LCM_CHECK_HR(h.Start(1));
    LCM_CHECK(fw.producer.GetRequest(&w, &hh, &active));
    LCM_CHECK_MSG(w == 1280 && hh == 720 && active, "%dx%d active=%d", w, hh, active);
    SampleInfo s;
    std::vector<uint8_t> img;
    char why[128] = {};
    LCM_CHECK(h.GetSample(&s));
    LCM_CHECK(s.kind == kSamplePlaceholder);
    LCM_CHECK(ReadNv12(s.sample.Get(), 1280, 720, &img));
    LCM_CHECK_MSG(CheckPlaceholder(img, 1280, 720, why, sizeof(why)), "%s", why);
    // A 1080p frame does not match the negotiated size: rejected.
    LCM_CHECK_HR(fw.WriteUniform(1920, 1080, 100, 1));
    for (int i = 0; i < 3; ++i) {
        LCM_CHECK(h.GetSample(&s));
        LCM_CHECK(s.kind == kSamplePlaceholder);
    }
    LCM_CHECK_HR(fw.WriteUniform(1280, 720, 120, 2));
    LCM_CHECK(SampleUntil(h, kSampleNewFrame, 1000, &s));
    LCM_CHECK(ReadNv12(s.sample.Get(), 1280, 720, &img));
    LCM_CHECK(UniformLuma(img, 1280, 720, 120));
    LCM_CHECK(h.Stats().width == 1280 && h.Stats().height == 720);
    LCM_CHECK_HR(h.Stop());
    LCM_CHECK(fw.producer.GetRequest(&w, &hh, &active));
    LCM_CHECK(!active);
    // Back to 1080p: the 720p frame must not be shown.
    LCM_CHECK_HR(h.Start(0));
    LCM_CHECK(fw.producer.GetRequest(&w, &hh, &active));
    LCM_CHECK(w == 1920 && hh == 1080 && active);
    fw.producer.Heartbeat();
    LCM_CHECK(h.GetSample(&s));
    LCM_CHECK(s.kind == kSamplePlaceholder);
    LCM_CHECK(ReadNv12(s.sample.Get(), 1920, 1080, &img));
}

LCM_TEST("vcam.lifecycle_events_and_shutdown") {
    Harness h;
    LCM_CHECK_HR(h.Create());
    ComPtr<IMFPresentationDescriptor> pd;
    LCM_CHECK_HR(h.source->CreatePresentationDescriptor(&pd));
    LCM_CHECK(h.source->Pause() == MF_E_INVALID_STATE_TRANSITION);
    GUID bad_fmt = MFMediaType_Video;
    LCM_CHECK(h.source->Start(pd.Get(), &bad_fmt, nullptr) == MF_E_UNSUPPORTED_TIME_FORMAT);
    LCM_CHECK_HR(h.Start(0));
    SampleInfo s;
    LCM_CHECK(h.GetSample(&s));
    int64_t last_time = s.time;
    LCM_CHECK_HR(h.Stop());
    LCM_CHECK(h.stream->RequestSample(nullptr) == MF_E_MEDIA_SOURCE_WRONGSTATE);
    ComPtr<IMFMediaStream2> s2;
    LCM_CHECK_HR(h.stream.As(&s2));
    MF_STREAM_STATE state{};
    LCM_CHECK_HR(s2->GetStreamState(&state));
    LCM_CHECK(state == MF_STREAM_STATE_STOPPED);
    for (int i = 0; i < 5; ++i) {
        LCM_CHECK_HR(h.Start(0));
        LCM_CHECK_HR(s2->GetStreamState(&state));
        LCM_CHECK(state == MF_STREAM_STATE_RUNNING);
        LCM_CHECK(h.GetSample(&s));
        LCM_CHECK(s.discontinuity);
        LCM_CHECK(s.time > last_time);
        last_time = s.time;
        // Pending requests are dropped by Stop: no sample after MEStreamStopped.
        LCM_CHECK_HR(h.Request());
        LCM_CHECK_HR(h.Request());
        LCM_CHECK_HR(h.Request());
        LCM_CHECK_HR(h.Stop());
    }
    Sleep(100);
    const auto sh = h.stream_events->History();
    const auto oh = h.source_events->History();
    // Source: MENewStream, MESourceStarted, MESourceStopped, then (MEUpdatedStream, MESourceStarted, MESourceStopped) x5.
    std::vector<MediaEventType> expect_src = {MENewStream, MESourceStarted, MESourceStopped};
    for (int i = 0; i < 5; ++i) {
        expect_src.push_back(MEUpdatedStream);
        expect_src.push_back(MESourceStarted);
        expect_src.push_back(MESourceStopped);
    }
    LCM_CHECK_MSG(oh == expect_src, "source events %zu", oh.size());
    // Stream: started, samples, stopped; nothing after the last MEStreamStopped.
    int started = 0, stopped = 0;
    bool running = false;
    for (auto t : sh) {
        if (t == MEStreamStarted) { ++started; running = true; }
        else if (t == MEStreamStopped) { ++stopped; running = false; }
        else if (t == MEMediaSample) LCM_CHECK_MSG(running, "sample while stopped");
        else LCM_CHECK_MSG(false, "unexpected stream event %lu", static_cast<unsigned long>(t));
    }
    LCM_CHECK(started == 6 && stopped == 6);

    // Stream state API: stop/run via IMFMediaStream2.
    LCM_CHECK_HR(h.Start(0));
    LCM_CHECK_HR(s2->SetStreamState(MF_STREAM_STATE_STOPPED));
    LCM_CHECK(h.stream_events->WaitFor(MEStreamStopped, 1000));
    LCM_CHECK(h.stream->RequestSample(nullptr) == MF_E_MEDIA_SOURCE_WRONGSTATE);
    LCM_CHECK_HR(s2->SetStreamState(MF_STREAM_STATE_RUNNING));
    LCM_CHECK(h.stream_events->WaitFor(MEStreamStarted, 1000));
    LCM_CHECK(h.GetSample(&s));

    // Shutdown: every call fails with MF_E_SHUTDOWN.
    LCM_CHECK_HR(h.source->Shutdown());
    DWORD ch = 0;
    ComPtr<IMFPresentationDescriptor> pd2;
    ComPtr<IMFMediaEvent> ev;
    ComPtr<IMFAttributes> at;
    ComPtr<IMFStreamDescriptor> sd;
    ComPtr<IMFMediaSource> parent;
    LCM_CHECK(h.source->GetCharacteristics(&ch) == MF_E_SHUTDOWN);
    LCM_CHECK(h.source->CreatePresentationDescriptor(&pd2) == MF_E_SHUTDOWN);
    LCM_CHECK(h.source->Start(pd.Get(), nullptr, nullptr) == MF_E_SHUTDOWN);
    LCM_CHECK(h.source->Stop() == MF_E_SHUTDOWN);
    LCM_CHECK(h.source->Pause() == MF_E_SHUTDOWN);
    LCM_CHECK(h.source->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev) == MF_E_SHUTDOWN);
    LCM_CHECK(h.source->QueueEvent(MEUnknown, GUID_NULL, S_OK, nullptr) == MF_E_SHUTDOWN);
    LCM_CHECK(h.source->GetSourceAttributes(&at) == MF_E_SHUTDOWN);
    LCM_CHECK(h.source->GetStreamAttributes(0, &at) == MF_E_SHUTDOWN);
    LCM_CHECK(h.source->Shutdown() == MF_E_SHUTDOWN);
    LCM_CHECK(h.stream->RequestSample(nullptr) == MF_E_SHUTDOWN);
    LCM_CHECK(h.stream->GetStreamDescriptor(&sd) == MF_E_SHUTDOWN);
    LCM_CHECK(h.stream->GetMediaSource(&parent) == MF_E_SHUTDOWN);
    LCM_CHECK(h.stream->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev) == MF_E_SHUTDOWN);
    LCM_CHECK(s2->SetStreamState(MF_STREAM_STATE_RUNNING) == MF_E_SHUTDOWN);
    ComPtr<ILcmVcamDiagnostics> diag;
    lcmvcam::Stats st{};
    LCM_CHECK_HR(h.source.As(&diag));
    LCM_CHECK(diag->GetStats(&st) == MF_E_SHUTDOWN);
    const ULONGLONG end = GetTickCount64() + 2000;
    while ((!h.source_events->Ended() || !h.stream_events->Ended()) && GetTickCount64() < end) Sleep(5);
    LCM_CHECK(h.source_events->FinalStatus() == MF_E_SHUTDOWN);
    LCM_CHECK(h.stream_events->FinalStatus() == MF_E_SHUTDOWN);
}

LCM_TEST("vcam.rejects_malformed_shared_memory") {
    Harness h;
    LCM_CHECK_HR(h.Create());
    LCM_CHECK_HR(h.Start(0));
    FrameWriter fw(h.channel);
    LCM_CHECK(fw.Open());
    SampleInfo s;
    std::vector<uint8_t> img;
    // (a) wrong-size frames from a live producer: never accepted.
    for (int i = 0; i < 5; ++i) {
        LCM_CHECK_HR(fw.WriteUniform(640, 480, 200, 10 + i));
        LCM_CHECK(h.GetSample(&s));
        LCM_CHECK(s.kind == kSamplePlaceholder);
    }
    // (b) a valid frame, then hand-crafted malformed slots: the valid frame is repeated.
    LCM_CHECK_HR(fw.WriteUniform(1920, 1080, 90, 100));
    LCM_CHECK(SampleUntil(h, kSampleNewFrame, 1000, &s));
    Mapping m;
    LCM_CHECK(m.Open(h.channel, h.Stats().shm_global != 0));
    struct Fault { const char* name; void (*apply)(lcvcam::SlotHeader*, int64_t, uint32_t); };
    const Fault faults[] = {
        {"data_bytes", [](lcvcam::SlotHeader* sl, int64_t, uint32_t) { sl->data_bytes = lcvcam::kMaxFrameBytes + 4096; }},
        {"stride", [](lcvcam::SlotHeader* sl, int64_t, uint32_t) { sl->stride = 2048; }},
        {"width", [](lcvcam::SlotHeader* sl, int64_t, uint32_t) { sl->width = 1280; sl->height = 720; sl->stride = 1280; sl->data_bytes = 1280 * 720 * 3 / 2; }},
        {"offset_other_slot", [](lcvcam::SlotHeader* sl, int64_t, uint32_t idx) { sl->data_offset = lcvcam::SlotDataOffset((idx + 1) % lcvcam::kSlotCount); }},
        {"offset_out_of_range", [](lcvcam::SlotHeader* sl, int64_t, uint32_t) { sl->data_offset = lcvcam::kMappingBytes; }},
        {"torn", [](lcvcam::SlotHeader* sl, int64_t seq, uint32_t) { sl->seq_end = seq - 1; }},
        {"negative_size", [](lcvcam::SlotHeader* sl, int64_t, uint32_t) { sl->width = -1920; }},
    };
    for (const auto& f : faults) {
        const int64_t seq = m.h->latest + 1;
        const uint32_t idx = static_cast<uint32_t>(seq % lcvcam::kSlotCount);
        lcvcam::SlotHeader* sl = &m.h->slots[idx];
        // Fill the data with a different luma so an accepted fault would be visible.
        std::memset(reinterpret_cast<uint8_t*>(m.h) + lcvcam::SlotDataOffset(idx), 250, 1920 * 1080);
        sl->seq_begin = seq;
        sl->width = 1920;
        sl->height = 1080;
        sl->stride = 1920;
        sl->fourcc = 0x3231564Eu;
        sl->frame_sequence = 5000;
        sl->data_bytes = 1920 * 1080 * 3 / 2;
        sl->data_offset = lcvcam::SlotDataOffset(idx);
        sl->seq_end = seq;
        f.apply(sl, seq, idx);
        MemoryBarrier();
        m.h->latest = seq;
        m.h->producer_heartbeat_100ns = lcvcam::Now100ns();
        LCM_CHECK(h.GetSample(&s));
        LCM_CHECK_MSG(s.kind == kSampleRepeat && s.frame_sequence == 100, "fault %s kind=%u seq=%llu", f.name, s.kind, s.frame_sequence);
        LCM_CHECK(ReadNv12(s.sample.Get(), 1920, 1080, &img));
        LCM_CHECK_MSG(UniformLuma(img, 1920, 1080, 90), "fault %s leaked data", f.name);
    }
    // A valid write after the garbage is accepted again.
    LCM_CHECK_HR(fw.WriteUniform(1920, 1080, 60, 200));
    LCM_CHECK(SampleUntil(h, kSampleNewFrame, 1000, &s));
    LCM_CHECK(s.frame_sequence == 200);
    LCM_CHECK(ReadNv12(s.sample.Get(), 1920, 1080, &img));
    LCM_CHECK(UniformLuma(img, 1920, 1080, 60));
}

static void PacingRun(int outstanding, int count, double* fps, double* jitter_p95, double* max_ahead_ms, bool* contiguous) {
    Harness h;
    *contiguous = false;
    LCM_CHECK_HR(h.Create());
    LCM_CHECK_HR(h.Start(0));
    for (int i = 0; i < outstanding; ++i) LCM_CHECK_HR(h.Request());
    std::vector<SampleInfo> ss;
    ss.reserve(static_cast<size_t>(count));
    for (int i = 0; i < count; ++i) {
        SampleInfo s;
        LCM_CHECK(h.WaitSample(&s));
        s.sample.Reset();
        ss.push_back(std::move(s));
        if (i + outstanding < count) LCM_CHECK_HR(h.Request());
    }
    bool cont = true;
    std::vector<double> jit;
    double ahead = 0;
    for (size_t i = 0; i < ss.size(); ++i) {
        // Sample time is never in the future and close to "now".
        const double lag = static_cast<double>(ss[i].received_mf - ss[i].time) / 10000.0;
        ahead = std::max(ahead, lag);
        LCM_CHECK_MSG(lag >= -1.0, "sample time in the future by %.2f ms", -lag);
        if (i > 0) {
            if (ss[i].time - ss[i - 1].time != kDur) cont = false;
            jit.push_back(std::fabs(static_cast<double>(ss[i].received_qpc - ss[i - 1].received_qpc) / 10000.0 - 33.3333));
        }
    }
    const double elapsed = static_cast<double>(ss.back().received_qpc - ss.front().received_qpc) / 1e7;
    *fps = static_cast<double>(ss.size() - 1) / elapsed;
    *jitter_p95 = Percentile(jit, 0.95);
    *max_ahead_ms = ahead;
    *contiguous = cont;
}

LCM_TEST("vcam.pacing_30fps") {
    for (int outstanding : {1, 3}) {
        double fps = 0, jit = 0, lag = 0;
        bool cont = false;
        PacingRun(outstanding, 90, &fps, &jit, &lag, &cont);
        if (lcmtest::CurrentFailed()) return;
        char name[64];
        snprintf(name, sizeof(name), "vcam.pacing.q%d.fps", outstanding);
        LCM_METRIC(name, fps, "fps");
        snprintf(name, sizeof(name), "vcam.pacing.q%d.interval_jitter_p95", outstanding);
        LCM_METRIC(name, jit, "ms");
        snprintf(name, sizeof(name), "vcam.pacing.q%d.max_receipt_lag", outstanding);
        LCM_METRIC(name, lag, "ms");
        LCM_CHECK_MSG(cont, "sample times not contiguous (q=%d)", outstanding);
        LCM_CHECK_MSG(fps > 29.5 && fps < 30.5, "fps=%.3f", fps);
        LCM_CHECK_MSG(lag < 40.0, "lag=%.2f", lag);
    }
    // Slow consumer: requests every ~100 ms. Times stay on the 30 fps grid and close to now.
    Harness h;
    LCM_CHECK_HR(h.Create());
    LCM_CHECK_HR(h.Start(0));
    SampleInfo prev, s;
    LCM_CHECK(h.GetSample(&prev));
    for (int i = 0; i < 10; ++i) {
        Sleep(100);
        LCM_CHECK(h.GetSample(&s));
        const int64_t d = s.time - prev.time;
        LCM_CHECK_MSG(d > 0 && d % kDur == 0 && d >= 2 * kDur, "delta=%lld", d);
        const double lag = static_cast<double>(s.received_mf - s.time) / 10000.0;
        LCM_CHECK_MSG(lag >= -1.0 && lag < 40.0, "lag=%.2f", lag);
        prev = std::move(s);
    }
    LCM_CHECK(h.Stats().skipped_ticks > 10);
}

LCM_TEST("vcam.provided_allocator") {
    Harness h;
    LCM_CHECK_HR(h.Create());
    ComPtr<IMFVideoSampleAllocatorEx> alloc;
    LCM_CHECK_HR(MFCreateVideoSampleAllocatorEx(IID_PPV_ARGS(&alloc)));
    ComPtr<IMFSampleAllocatorControl> ac;
    LCM_CHECK_HR(h.source.As(&ac));
    LCM_CHECK_HR(ac->SetDefaultAllocator(0, alloc.Get()));
    LCM_CHECK(ac->SetDefaultAllocator(1, alloc.Get()) == MF_E_INVALIDSTREAMNUMBER);
    LCM_CHECK_HR(h.Start(0));
    LCM_CHECK(h.Stats().uses_provided_allocator == 1);
    LCM_CHECK(ac->SetDefaultAllocator(0, nullptr) == MF_E_INVALIDREQUEST); // not while running
    // Hold more samples than both pools (provided 8 + own 8): delivery continues
    // via MFCreateSample without stalling the 30 fps clock.
    std::vector<SampleInfo> held;
    const int64_t t_hold = lcvcam::Now100ns();
    for (int i = 0; i < 20; ++i) {
        SampleInfo s;
        LCM_CHECK_MSG(h.GetSample(&s), "sample %d", i);
        held.push_back(std::move(s));
    }
    const auto st = h.Stats();
    LCM_METRIC("vcam.allocator_fallbacks", static_cast<double>(st.allocator_fallbacks), "samples");
    LCM_CHECK(st.allocator_fallbacks >= 4);
    const double hold_ms = static_cast<double>(lcvcam::Now100ns() - t_hold) / 10000.0;
    LCM_METRIC("vcam.hold20_elapsed", hold_ms, "ms");
    LCM_CHECK_MSG(hold_ms < 20 * 33.4 + 50, "pool exhaustion stalled delivery: %.1f ms", hold_ms);
    for (size_t i = 1; i < held.size(); ++i) LCM_CHECK(held[i].time - held[i - 1].time == kDur);
    std::vector<uint8_t> img;
    char why[128] = {};
    for (auto& s : held) {
        LCM_CHECK(ReadNv12(s.sample.Get(), 1920, 1080, &img));
    }
    LCM_CHECK_MSG(CheckPlaceholder(img, 1920, 1080, why, sizeof(why)), "%s", why);
    held.clear();
    // After release, pooled samples are used again. The allocator gets them back via
    // the tracked-sample callback, so wait until its pool reports them free (the
    // source only takes a pooled sample when that cannot block).
    ComPtr<IMFVideoSampleAllocatorCallback> pool;
    LCM_CHECK_HR(alloc.As(&pool));
    LONG free_count = 0;
    for (int i = 0; i < 200 && (FAILED(pool->GetFreeSampleCount(&free_count)) || free_count < 5); ++i) Sleep(5);
    LCM_CHECK_MSG(free_count >= 5, "provided allocator has %ld free samples after release", free_count);
    const uint64_t before = h.Stats().allocator_fallbacks;
    for (int i = 0; i < 5; ++i) {
        SampleInfo s;
        LCM_CHECK(h.GetSample(&s));
    }
    LCM_CHECK(h.Stats().allocator_fallbacks == before);
}

LCM_TEST("vcam.invalid_media_type_rejected") {
    Harness h;
    LCM_CHECK_HR(h.Create());
    ComPtr<IMFPresentationDescriptor> pd;
    LCM_CHECK_HR(h.source->CreatePresentationDescriptor(&pd));
    BOOL sel = FALSE;
    ComPtr<IMFStreamDescriptor> sd;
    LCM_CHECK_HR(pd->GetStreamDescriptorByIndex(0, &sel, &sd));
    ComPtr<IMFMediaTypeHandler> th;
    LCM_CHECK_HR(sd->GetMediaTypeHandler(&th));
    ComPtr<IMFMediaType> t;
    LCM_CHECK_HR(MFCreateMediaType(&t));
    t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    t->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    MFSetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, 640, 480);
    MFSetAttributeRatio(t.Get(), MF_MT_FRAME_RATE, 30, 1);
    const HRESULT set = th->SetCurrentMediaType(t.Get());
    if (SUCCEEDED(set)) {
        PROPVARIANT v;
        PropVariantInit(&v);
        LCM_CHECK(h.source->Start(pd.Get(), &GUID_NULL, &v) == MF_E_INVALIDMEDIATYPE);
    }
    LCM_METRIC("vcam.handler_accepts_foreign_type", SUCCEEDED(set) ? 1 : 0, "bool");
    LCM_CHECK(h.source->Start(nullptr, nullptr, nullptr) == E_INVALIDARG);
}

LCM_TEST("vcam.registration_api_unregistered") {
    // Precondition on this PC: no HKLM registration.
    HKEY k = nullptr;
    const bool hklm = RegOpenKeyExW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Classes\\CLSID\\" LCM_VCAM_SOURCE_CLSID_STRING L"\\InprocServer32", 0,
                                    KEY_READ | KEY_WOW64_64KEY, &k) == ERROR_SUCCESS;
    if (k) RegCloseKey(k);
    if (hklm) {
        std::printf("    SKIP: the media source is registered machine-wide on this PC\n");
        return;
    }
    LCM_CHECK(lcm_virtual_camera_source_registered() == 0);
    lcm_virtual_camera* cam = reinterpret_cast<lcm_virtual_camera*>(1);
    const lcm_result r = lcm_virtual_camera_create(LCM_VCAM_FRIENDLY_NAME, LCM_VCAM_LIFETIME_SESSION, LCM_VCAM_ACCESS_CURRENT_USER, &cam);
    LCM_CHECK_MSG(r == REGDB_E_CLASSNOTREG, "hr=0x%08X", static_cast<unsigned>(r));
    LCM_CHECK(cam == nullptr);
    wchar_t msg[512] = {};
    lcm_last_error_message(msg, 512);
    LCM_CHECK(wcsstr(msg, L"登録されていません") != nullptr);
    LCM_CHECK(lcm_virtual_camera_create(nullptr, 0, 0, &cam) == E_INVALIDARG);
    LCM_CHECK(lcm_virtual_camera_create(L"", 0, 0, &cam) == E_INVALIDARG);
    LCM_CHECK(lcm_virtual_camera_create(L"x", 7, 0, &cam) == E_INVALIDARG);
    LCM_CHECK(lcm_virtual_camera_create(L"x", 0, 7, &cam) == E_INVALIDARG);
    LCM_CHECK(lcm_virtual_camera_create(L"x", 0, 0, nullptr) == E_POINTER);
    LCM_CHECK(lcm_virtual_camera_remove_system(nullptr, 0) == E_INVALIDARG);
    LCM_CHECK(lcm_virtual_camera_remove_system(L"x", 9) == E_INVALIDARG);
    lcm_virtual_camera_close(nullptr);
}

LCM_TEST("vcam.dll_registration") {
    Dll& d = GetDll();
    const std::wstring hkcu_key = L"Software\\Classes\\CLSID\\" LCM_VCAM_SOURCE_CLSID_STRING;
    // Machine-wide registration present (installed by the MSI or Register-VirtualCamera.ps1):
    // check it through the registration API and leave it untouched (no DllRegisterServer /
    // DllUnregisterServer calls, nothing written to HKLM).
    wchar_t machine_dll[MAX_PATH * 2] = {};
    DWORD machine_bytes = sizeof(machine_dll);
    const bool machine = RegGetValueW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Classes\\CLSID\\" LCM_VCAM_SOURCE_CLSID_STRING L"\\InprocServer32", nullptr,
                                      RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ | RRF_SUBKEY_WOW6464KEY, nullptr, machine_dll, &machine_bytes) == ERROR_SUCCESS;
    if (machine) {
        const DWORD attr = GetFileAttributesW(machine_dll);
        LCM_CHECK_MSG(attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_DIRECTORY), "machine registration points to a missing file: %ls", machine_dll);
        LCM_CHECK(lcm_virtual_camera_source_registered() == 1);
        std::printf("    SKIP DllRegisterServer / unregistered checks: registered machine-wide (%ls)\n", machine_dll);
        HKEY k = nullptr;
        LCM_CHECK(RegOpenKeyExW(HKEY_CURRENT_USER, hkcu_key.c_str(), 0, KEY_READ, &k) == ERROR_FILE_NOT_FOUND); // no stale test registration
    } else if (!IsElevated()) {
        // Machine-wide registration needs elevation and must not silently fall back to HKCU.
        const HRESULT r = d.register_server();
        LCM_CHECK_MSG(r == HRESULT_FROM_WIN32(ERROR_ACCESS_DENIED), "hr=0x%08X", static_cast<unsigned>(r));
        HKEY k = nullptr;
        LCM_CHECK(RegOpenKeyExW(HKEY_CURRENT_USER, hkcu_key.c_str(), 0, KEY_READ, &k) == ERROR_FILE_NOT_FOUND);
        LCM_CHECK(lcm_virtual_camera_source_registered() == 0);
        LCM_CHECK(FAILED(d.unregister_server()) || true); // must not crash
    } else {
        std::printf("    SKIP DllRegisterServer check: elevated process (would write HKLM)\n");
    }
    // HKCU test registration -> CoCreateInstance.
    LCM_CHECK_HR(d.set_channel(NewChannel().c_str()));
    LCM_CHECK_HR(d.register_hkcu());
    struct Cleanup { Dll& d; ~Cleanup() { d.unregister_hkcu(); } } cleanup{d};
    wchar_t value[MAX_PATH] = {};
    DWORD bytes = sizeof(value);
    LCM_CHECK(RegGetValueW(HKEY_CURRENT_USER, (hkcu_key + L"\\InprocServer32").c_str(), nullptr, RRF_RT_REG_SZ, nullptr, value, &bytes) == ERROR_SUCCESS);
    LCM_CHECK(_wcsicmp(value, d.path.c_str()) == 0);
    bytes = sizeof(value);
    LCM_CHECK(RegGetValueW(HKEY_CURRENT_USER, (hkcu_key + L"\\InprocServer32").c_str(), L"ThreadingModel", RRF_RT_REG_SZ, nullptr, value, &bytes) == ERROR_SUCCESS);
    LCM_CHECK(wcscmp(value, L"Both") == 0);
    {
        ComPtr<IMFActivate> act;
        LCM_CHECK_HR(CoCreateInstance(SourceClsid(), nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&act)));
        ComPtr<IMFMediaSource> src;
        LCM_CHECK_HR(act->ActivateObject(IID_PPV_ARGS(&src)));
        ComPtr<IMFMediaSource> again;
        LCM_CHECK_HR(act->ActivateObject(IID_PPV_ARGS(&again)));
        LCM_CHECK(src.Get() == again.Get()); // one source per activation object
        DWORD ch = 0;
        LCM_CHECK_HR(src->GetCharacteristics(&ch));
        LCM_CHECK(ch == MFMEDIASOURCE_IS_LIVE);
        LCM_CHECK_HR(act->ShutdownObject());
        LCM_CHECK(src->GetCharacteristics(&ch) == MF_E_SHUTDOWN);
        // The factory also hands out the source directly.
        ComPtr<IMFMediaSource> direct;
        LCM_CHECK_HR(CoCreateInstance(SourceClsid(), nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&direct)));
        LCM_CHECK_HR(direct->Shutdown());
    }
    LCM_CHECK_HR(d.unregister_hkcu());
    HKEY k = nullptr;
    LCM_CHECK(RegOpenKeyExW(HKEY_CURRENT_USER, hkcu_key.c_str(), 0, KEY_READ, &k) == ERROR_FILE_NOT_FOUND);
    LCM_CHECK_HR(d.unregister_hkcu()); // idempotent
}

// Must stay the last test of this file: every object of the previous tests is released.
LCM_TEST("vcam.dll_can_unload_after_release") {
    Dll& d = GetDll();
    CoFreeUnusedLibrariesEx(0, 0);
    LCM_CHECK(d.can_unload_now() == S_OK);
    {
        Harness h;
        LCM_CHECK_HR(h.Create());
        LCM_CHECK(d.can_unload_now() == S_FALSE);
    }
    LCM_CHECK(d.can_unload_now() == S_OK);
}
