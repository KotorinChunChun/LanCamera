// LanCamera virtual camera: IMFActivate returned by the class factory.
// Copyright (c) 2026 KotorinChunChun. MIT License.
//
// The Frame Server CoCreates the CLSID as IMFActivate and calls ActivateObject to
// obtain the media source. No associated camera sources are requested
// (MF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES is not set): the virtual
// camera never wraps or opens a physical camera.
#pragma once
#include "media_source.h"

namespace lcmvcam {

class Activate final
    : public wrl::RuntimeClass<wrl::RuntimeClassFlags<wrl::ClassicCom>, wrl::ChainInterfaces<IMFActivate, IMFAttributes>>,
      private ModuleObject {
public:
    Activate() = default;
    ~Activate() override = default;
    HRESULT RuntimeClassInitialize();

    // IMFActivate
    IFACEMETHODIMP ActivateObject(REFIID riid, void** ppv) override;
    IFACEMETHODIMP ShutdownObject() override;
    IFACEMETHODIMP DetachObject() override;

    // IMFAttributes (forwarded to an internal store)
    IFACEMETHODIMP GetItem(REFGUID k, PROPVARIANT* v) override { return attrs_->GetItem(k, v); }
    IFACEMETHODIMP GetItemType(REFGUID k, MF_ATTRIBUTE_TYPE* t) override { return attrs_->GetItemType(k, t); }
    IFACEMETHODIMP CompareItem(REFGUID k, REFPROPVARIANT v, BOOL* r) override { return attrs_->CompareItem(k, v, r); }
    IFACEMETHODIMP Compare(IMFAttributes* o, MF_ATTRIBUTES_MATCH_TYPE m, BOOL* r) override { return attrs_->Compare(o, m, r); }
    IFACEMETHODIMP GetUINT32(REFGUID k, UINT32* v) override { return attrs_->GetUINT32(k, v); }
    IFACEMETHODIMP GetUINT64(REFGUID k, UINT64* v) override { return attrs_->GetUINT64(k, v); }
    IFACEMETHODIMP GetDouble(REFGUID k, double* v) override { return attrs_->GetDouble(k, v); }
    IFACEMETHODIMP GetGUID(REFGUID k, GUID* v) override { return attrs_->GetGUID(k, v); }
    IFACEMETHODIMP GetStringLength(REFGUID k, UINT32* l) override { return attrs_->GetStringLength(k, l); }
    IFACEMETHODIMP GetString(REFGUID k, LPWSTR s, UINT32 n, UINT32* l) override { return attrs_->GetString(k, s, n, l); }
    IFACEMETHODIMP GetAllocatedString(REFGUID k, LPWSTR* s, UINT32* l) override { return attrs_->GetAllocatedString(k, s, l); }
    IFACEMETHODIMP GetBlobSize(REFGUID k, UINT32* n) override { return attrs_->GetBlobSize(k, n); }
    IFACEMETHODIMP GetBlob(REFGUID k, UINT8* b, UINT32 n, UINT32* l) override { return attrs_->GetBlob(k, b, n, l); }
    IFACEMETHODIMP GetAllocatedBlob(REFGUID k, UINT8** b, UINT32* n) override { return attrs_->GetAllocatedBlob(k, b, n); }
    IFACEMETHODIMP GetUnknown(REFGUID k, REFIID r, LPVOID* p) override { return attrs_->GetUnknown(k, r, p); }
    IFACEMETHODIMP SetItem(REFGUID k, REFPROPVARIANT v) override { return attrs_->SetItem(k, v); }
    IFACEMETHODIMP DeleteItem(REFGUID k) override { return attrs_->DeleteItem(k); }
    IFACEMETHODIMP DeleteAllItems() override { return attrs_->DeleteAllItems(); }
    IFACEMETHODIMP SetUINT32(REFGUID k, UINT32 v) override { return attrs_->SetUINT32(k, v); }
    IFACEMETHODIMP SetUINT64(REFGUID k, UINT64 v) override { return attrs_->SetUINT64(k, v); }
    IFACEMETHODIMP SetDouble(REFGUID k, double v) override { return attrs_->SetDouble(k, v); }
    IFACEMETHODIMP SetGUID(REFGUID k, REFGUID v) override { return attrs_->SetGUID(k, v); }
    IFACEMETHODIMP SetString(REFGUID k, LPCWSTR v) override { return attrs_->SetString(k, v); }
    IFACEMETHODIMP SetBlob(REFGUID k, const UINT8* b, UINT32 n) override { return attrs_->SetBlob(k, b, n); }
    IFACEMETHODIMP SetUnknown(REFGUID k, IUnknown* p) override { return attrs_->SetUnknown(k, p); }
    IFACEMETHODIMP LockStore() override { return attrs_->LockStore(); }
    IFACEMETHODIMP UnlockStore() override { return attrs_->UnlockStore(); }
    IFACEMETHODIMP GetCount(UINT32* n) override { return attrs_->GetCount(n); }
    IFACEMETHODIMP GetItemByIndex(UINT32 i, GUID* k, PROPVARIANT* v) override { return attrs_->GetItemByIndex(i, k, v); }
    IFACEMETHODIMP CopyAllItems(IMFAttributes* d) override { return attrs_->CopyAllItems(d); }

private:
    std::mutex mutex_;
    ComPtr<IMFAttributes> attrs_;
    ComPtr<MediaSource> source_;
};

} // namespace lcmvcam
