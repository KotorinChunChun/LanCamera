// LanCamera virtual camera: module state. Copyright (c) 2026 KotorinChunChun. MIT License.
#pragma once
#include <windows.h>
#include <string>

namespace lcmvcam {

// COM object / server-lock count for DllCanUnloadNow.
void ModuleAddRef();
void ModuleRelease();
long ModuleRefCount();

// Shared-memory channel for newly created media sources (LCM_VCAM_CHANNEL unless
// overridden by the test-only export LcmVcamSetChannelForTest).
std::wstring CurrentChannel();

// Debug output (OutputDebugString, prefixed "LanCamera.VCam: "). No file logging:
// the DLL runs inside the Frame Server service.
void Trace(const wchar_t* fmt, ...);

// Base that keeps the module alive while a COM object exists.
struct ModuleObject {
    ModuleObject() { ModuleAddRef(); }
    ~ModuleObject() { ModuleRelease(); }
    ModuleObject(const ModuleObject&) = delete;
    ModuleObject& operator=(const ModuleObject&) = delete;
};

} // namespace lcmvcam
