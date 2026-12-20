// Optional two-process synthetic transfer comparison. No camera or registration.
#include <windows.h>
#include <d3d11_1.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <algorithm>
#include <cstdio>
#include <string>
#include <vector>
#pragma comment(lib, "d3d11.lib")

namespace {
using Microsoft::WRL::ComPtr;
void Check(HRESULT hr) { if (hr != S_OK) throw hr; }
struct Handle {
    HANDLE value = nullptr;
    ~Handle() { if (value) CloseHandle(value); }
};
}

int CompareTexture(bool writer) try {
    wchar_t id[40]{};
    const auto n = GetEnvironmentVariableW(L"LCM_TEXTURE_ID", id, ARRAYSIZE(id));
    if (n != 32 || wcsspn(id, L"0123456789abcdef") != 32) return 2;
    const auto name = std::wstring(L"Local\\LanCamera.Test.Texture.") + id;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    Check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0,
                             D3D11_SDK_VERSION, &device, nullptr, &context));
    ComPtr<ID3D11Texture2D> shared, staging;
    D3D11_TEXTURE2D_DESC d{};
    d.Width = 1920; d.Height = 1080; d.Format = DXGI_FORMAT_NV12;
    d.MipLevels = d.ArraySize = d.SampleDesc.Count = 1;
    Handle handle;
    const DWORD access = DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE;
    if (writer) {
        d.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX;
        Check(device->CreateTexture2D(&d, nullptr, &shared));
        ComPtr<IDXGIResource1> resource;
        Check(shared.As(&resource));
        Check(resource->CreateSharedHandle(nullptr, access, name.c_str(), &handle.value));
    } else {
        ComPtr<ID3D11Device1> other;
        Check(device.As(&other));
        Check(other->OpenSharedResourceByName(name.c_str(), access, IID_PPV_ARGS(&shared)));
        d.Usage = D3D11_USAGE_STAGING;
        d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        Check(device->CreateTexture2D(&d, nullptr, &staging));
    }
    ComPtr<IDXGIKeyedMutex> mutex;
    Check(shared.As(&mutex));
    LARGE_INTEGER freq{};
    QueryPerformanceFrequency(&freq);
    std::vector<unsigned char> pixels(1920u * 1620u, 128);
    std::vector<double> delays;
    if (writer) { puts("ready"); fflush(stdout); }
    for (unsigned char i = 1; i <= 90; ++i) {
        if (writer) {
            Check(mutex->AcquireSync(0, 10000));
            if (i == 46) Sleep(800);
            std::fill_n(pixels.begin(), 1920u * 1080u, i);
            LARGE_INTEGER now{};
            QueryPerformanceCounter(&now);
            memcpy(pixels.data(), &now, sizeof(now));
            context->UpdateSubresource(shared.Get(), 0, nullptr, pixels.data(), 1920, 0);
            context->Flush();
            Check(mutex->ReleaseSync(1));
            Sleep(33);
        } else {
            if (i == 46 && mutex->AcquireSync(1, 250) != WAIT_TIMEOUT) return 3;
            Check(mutex->AcquireSync(1, 5000));
            context->CopyResource(staging.Get(), shared.Get());
            D3D11_MAPPED_SUBRESOURCE mapped{};
            Check(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &mapped));
            LARGE_INTEGER start{}, end{};
            memcpy(&start, mapped.pData, sizeof(start));
            QueryPerformanceCounter(&end);
            const auto* p = static_cast<const unsigned char*>(mapped.pData);
            const bool valid = p[10] == i && p[1079 * mapped.RowPitch + 1919] == i && p[1080 * mapped.RowPitch] == 128;
            context->Unmap(staging.Get(), 0);
            Check(mutex->ReleaseSync(0));
            if (!valid) return 4;
            if (i > 1) delays.push_back(1000.0 * static_cast<double>(end.QuadPart - start.QuadPart) / static_cast<double>(freq.QuadPart));
        }
    }
    if (!writer) {
        std::sort(delays.begin(), delays.end());
        printf("NV12 90/90, pause timeout + resume OK, upload to readback without first p50=%.2fms p95=%.2fms\n",
               delays[44], delays[84]);
    }
    return 0;
} catch (HRESULT hr) {
    printf("texture transfer failed 0x%08lX\n", static_cast<unsigned long>(hr));
    return 1;
}
