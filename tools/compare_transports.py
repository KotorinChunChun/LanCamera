"""Offline transport comparison for LanCamera. Python 3.12 x64, libdatachannel 0.25.0, pylibsrtp 1.2.0.
Unpack the upstream Windows x64 zip under .artifacts/delivery/rtc and install pylibsrtp
with pip --target .artifacts/delivery/compare-deps. Requires FFmpeg with libx264.
The test uses synthetic video and loopback only. No signaling or STUN server.
"""
import ctypes as c
import json
import os
from pathlib import Path
import random
import re
import socket
import struct
import subprocess
import sys
import threading
import time
from time import perf_counter as now

root = Path(__file__).resolve().parents[1] / ".artifacts" / "delivery"
sys.path.insert(0, str(root / "compare-deps"))
import pylibsrtp as srtp

ip = "127.0.0.1"
ssrc = 123456
dll = c.CDLL(str(root / "rtc/libdatachannel-v0.25.0-windows-x64/bin/datachannel.dll"))
I, P, S, B, U = c.c_int, c.c_void_p, c.c_char_p, c.c_bool, c.c_uint16


class Config(c.Structure):
    _fields_ = list(zip("servers count proxy bind cert pem key password policy tcp mux manual media begin end mtu maxsize insecure".split(),
                        (P, I, S, S, I, S, S, S, I, B, B, B, B, U, U, I, I, B)))


class Track(c.Structure):
    _fields_ = list(zip("direction codec pt ssrc mid name msid id profile".split(), (I, I, I, c.c_uint32, S, S, S, S, S)))


def check(code):
    if code < 0:
        raise RuntimeError("libdatachannel error " + str(code))
    return code


class WebRTC:
    def __init__(self, receive):
        self.ids = []
        self.tracks = []
        self.received = receive
        self.refs = []

    def open(self):
        config = Config(bind=ip.encode(), manual=True, media=True)
        for _ in range(2):
            self.ids.append(check(dll.rtcCreatePeerConnection(c.byref(config))))
        a, b = self.ids
        received_track = threading.Event()

        @c.CFUNCTYPE(None, I, P, I, P)
        def read(_, data, size, ctx):
            if size > 12:
                self.received(c.string_at(data, size))

        @c.CFUNCTYPE(None, I, I, P)
        def track(_, idx, ctx):
            self.tracks.append(idx)
            dll.rtcSetMessageCallback(idx, read)
            received_track.set()

        self.refs.extend([track, read])
        check(dll.rtcSetTrackCallback(b, track))
        args = Track(1, 0, 96, ssrc, b"video", b"test", b"camera", b"source", b"packetization-mode=1;profile-level-id=42e01f")
        self.tx = check(dll.rtcAddTrackEx(a, c.byref(args)))
        self.tracks.append(self.tx)
        for src, dst, kind in ((a, b, b"offer"), (b, a, b"answer")):
            done = threading.Event()

            @c.CFUNCTYPE(None, I, I, P)
            def gather(_, status, ctx, signal=done):
                if status == 2:
                    signal.set()

            self.refs.append(gather)
            check(dll.rtcSetGatheringStateChangeCallback(src, gather))
            check(dll.rtcSetLocalDescription(src, kind))
            if not done.wait(5):
                raise TimeoutError("ICE gathering")
            buf = c.create_string_buffer(65536)
            check(dll.rtcGetLocalDescription(src, buf, len(buf)))
            candidates = [v.split()[4] for v in buf.value.splitlines() if v.startswith(b"a=candidate:")]
            if not candidates or any(v != ip.encode() for v in candidates):
                raise RuntimeError("No isolated loopback ICE candidate")
            check(dll.rtcSetRemoteDescription(dst, buf, kind))
        deadline = now() + 5
        while not received_track.is_set() or not all(dll.rtcIsOpen(i) for i in self.tracks):
            if now() >= deadline:
                raise TimeoutError("DTLS handshake")
            time.sleep(.005)

    def send(self, raw):
        check(dll.rtcSendMessage(self.tx, raw, len(raw)))

    def close(self):
        for idx in self.tracks:
            dll.rtcDeleteTrack(idx)
        for idx in self.ids:
            dll.rtcDeletePeerConnection(idx)


class Srtp:
    def __init__(self, receive):
        self.received = receive
        self.stop = threading.Event()
        self.a = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.b = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.thread = None

    def open(self):
        key = os.urandom(30)
        self.tx = srtp.Session(srtp.Policy(key=key, ssrc_type=srtp.Policy.SSRC_SPECIFIC, ssrc_value=ssrc))
        self.rx = srtp.Session(srtp.Policy(key=key, ssrc_type=srtp.Policy.SSRC_SPECIFIC, ssrc_value=ssrc))
        self.a.bind((ip, 0))
        self.b.bind((ip, 0))
        self.b.settimeout(.05)
        self.a.connect(self.b.getsockname())
        self.b.connect(self.a.getsockname())
        self.thread = threading.Thread(target=self.read)
        self.thread.start()

    def read(self):
        while not self.stop.is_set():
            try:
                self.received(self.rx.unprotect(self.b.recv(1500)))
            except TimeoutError:
                pass

    def send(self, raw):
        self.a.send(self.tx.protect(raw))

    def close(self):
        self.stop.set()
        if self.thread:
            self.thread.join()
        self.a.close()
        self.b.close()


dll.rtcIsOpen.restype = B

def video():
    bytestream = subprocess.check_output([
        "ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30",
        "-frames:v", "90", "-c:v", "libx264", "-profile:v", "baseline", "-preset", "veryfast",
        "-tune", "zerolatency", "-b:v", "2M", "-x264-params", "aud=1:keyint=30:scenecut=0:threads=1",
        "-f", "h264", "pipe:1"])
    frames = []
    seq = 1
    for nal in re.split(b"\x00\x00\x00?\x01", bytestream):
        if not nal:
            continue
        if nal[0] & 31 == 9:
            frames.append([])
        if len(nal) <= 1100:
            frames[-1].append(nal)
        else:
            for off in range(1, len(nal), 1098):
                flags = (128 if off == 1 else 0) | (64 if off+1098 >= len(nal) else 0)
                frames[-1].append(bytes([(nal[0] & 224) | 28, (nal[0] & 31) | flags]) + nal[off:off+1098])
    assert len(frames) == 90
    for i, units in enumerate(frames):
        for j, data in enumerate(units):
            header = struct.pack("!BBHII", 128, 96 | (128 if j == len(units)-1 else 0), seq, 90000 + i * 3000, ssrc)
            units[j] = header + data
            seq += 1
    return frames


def trial(transport, frames):
    received = {}
    duplicates = 0

    def on_packet(packet):
        nonlocal duplicates
        if packet[1] & 127 == 96:
            if packet in received:
                duplicates += 1
            received[packet] = now()

    pipe = transport(on_packet)
    t0 = now()
    try:
        pipe.open()
        opened = now()
        records = []
        for condition in ("clean", "delay40", "loss2pct", "cap1600kbps"):
            rng = random.Random(42)
            # Distinct RTP sequence and timestamps per condition on a single live connection.
            offset = len(records) * 9000
            current = [[p[:2] + struct.pack("!HI", int.from_bytes(p[2:4], "big") + offset,
                        int.from_bytes(p[4:8], "big") + offset*100) + p[8:] for p in f] for f in frames]
            assert sum(map(len, current)) < 9000
            cpu = time.process_time()
            start = ready = now()
            sent, skipped = 0, 0
            for i, group in enumerate(current):
                due = start + i/30
                for raw in group:
                    if condition == "loss2pct" and rng.random() < .02:
                        skipped += 1
                        continue
                    if condition == "cap1600kbps":
                        ready = max(ready, due) + len(raw)/200000
                        if ready - due > .15:
                            ready -= len(raw)/200000
                            skipped += 1
                            continue
                    else:
                        ready = due + (.04 if condition == "delay40" else 0)
                    wait = ready - now()
                    if wait > 0:
                        time.sleep(wait)
                    pipe.send(raw)
                    sent += 1
            time.sleep(.2)
            times = []
            late = []
            for i, group in enumerate(current):
                if all(p in received for p in group):
                    end = max(received[p] for p in group)
                    times.append(end)
                    late.append(1000*(end-start-i/30))
            if not times or (condition == "clean" and len(times) != len(frames)):
                raise RuntimeError(f"{transport.__name__} {condition}: {len(times)} complete frames, {len(received)} packets")
            times.sort()
            late.sort()
            records.append(dict(mode=condition, complete=len(times), total=len(frames), sent=sent, skipped=skipped,
                                firstMs=round((times[0]-start)*1000, 2), p95Ms=round(late[int(.95*len(late))],2),
                                maxGapMs=round(max(b-a for a,b in zip([start]+times,times+[max(times[-1],start+3)]))*1000,2),
                                cpuMs=round((time.process_time()-cpu)*1000,1)))
        return dict(transport=transport.__name__, setupMs=round((opened-t0)*1000,2), duplicates=duplicates, runs=records)
    finally:
        pipe.close()


if __name__ == "__main__":
    try:
        samples = video()
        for protocol in (WebRTC, Srtp):
            print(json.dumps(trial(protocol, samples)), flush=True)
    finally:
        dll.rtcCleanup()
