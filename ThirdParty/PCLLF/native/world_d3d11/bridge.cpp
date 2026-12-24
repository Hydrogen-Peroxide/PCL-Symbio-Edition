// SPDX-License-Identifier: MPL-2.0
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <d3d9.h>
#include <wrl/client.h>
#include <stdint.h>
#include <new>
#include <cstring>
#include "vs.h"
#include "ps.h"
using Microsoft::WRL::ComPtr;
#define API extern "C" __declspec(dllexport)
#define CHECK(expr) do { HRESULT r_=(expr); if(FAILED(r_)) return r_; } while(false)

struct Buffer {
    ComPtr<ID3D11Buffer> storage;
    ComPtr<ID3D11ShaderResourceView> srv;
    UINT capacity=0;
};

struct Device {
    ComPtr<IDirect3D9Ex> api9;
    ComPtr<IDirect3DDevice9Ex> d9;
    ComPtr<ID3D11Device> d;
    ComPtr<ID3D11DeviceContext> ctx;
    ComPtr<ID3D11VertexShader> vertex;
    ComPtr<ID3D11PixelShader> pixel;
    ComPtr<ID3D11Buffer> parameters;
    ComPtr<ID3D11Texture2D> target,shared,readback;
    ComPtr<ID3D11RenderTargetView> view;
    ComPtr<IDirect3DTexture9> shared9;
    ComPtr<IDirect3DSurface9> surface;
    Buffer resources[8];
    UINT width=0,height=0;
    static constexpr UINT parameterBytes=160;

    HRESULT init() {
        CHECK(Direct3DCreate9Ex(D3D_SDK_VERSION,&api9));
        D3DPRESENT_PARAMETERS present={};
        present.BackBufferWidth=1;
        present.BackBufferHeight=1;
        present.BackBufferFormat=D3DFMT_UNKNOWN;
        present.Windowed=TRUE;
        present.SwapEffect=D3DSWAPEFFECT_DISCARD;
        present.hDeviceWindow=GetDesktopWindow();
        // WPF requires a multithreaded device. Do not create a child window or a swap chain for presentation.
        CHECK(api9->CreateDeviceEx(D3DADAPTER_DEFAULT,D3DDEVTYPE_HAL,present.hDeviceWindow,
            D3DCREATE_HARDWARE_VERTEXPROCESSING|D3DCREATE_MULTITHREADED|D3DCREATE_FPU_PRESERVE,&present,nullptr,&d9));
        LUID luid{};
        CHECK(api9->GetAdapterLUID(D3DADAPTER_DEFAULT,&luid));
        ComPtr<IDXGIFactory1> factory;
        CHECK(CreateDXGIFactory1(IID_PPV_ARGS(&factory)));
        ComPtr<IDXGIAdapter1> adapter;
        for(UINT i=0;;i++) {
            CHECK(factory->EnumAdapters1(i,adapter.ReleaseAndGetAddressOf()));
            DXGI_ADAPTER_DESC1 info{};
            CHECK(adapter->GetDesc1(&info));
            if(info.AdapterLuid.HighPart==luid.HighPart && info.AdapterLuid.LowPart==luid.LowPart) break;
        }
        const D3D_FEATURE_LEVEL levels[]={D3D_FEATURE_LEVEL_11_0};
        CHECK(D3D11CreateDevice(adapter.Get(),D3D_DRIVER_TYPE_UNKNOWN,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            levels,1,D3D11_SDK_VERSION,&d,nullptr,&ctx));
        CHECK(d->CreateVertexShader(code_vs,sizeof(code_vs),nullptr,&vertex));
        CHECK(d->CreatePixelShader(code_ps,sizeof(code_ps),nullptr,&pixel));
        D3D11_BUFFER_DESC constants={};
        constants.ByteWidth=parameterBytes;
        constants.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
        CHECK(d->CreateBuffer(&constants,nullptr,&parameters));
        return S_OK;
    }
    HRESULT resize(UINT w,UINT h) {
        if(!w || w>4096 || !h || h>4096) return E_INVALIDARG;
        if(w==width && h==height && view && surface) return S_OK;
        ctx->ClearState();
        width=height=0;
        target.Reset();shared.Reset();view.Reset();surface.Reset();shared9.Reset();readback.Reset();
        HANDLE share=nullptr;
        CHECK(d9->CreateTexture(w,h,1,D3DUSAGE_RENDERTARGET,D3DFMT_A8R8G8B8,D3DPOOL_DEFAULT,&shared9,&share));
        CHECK(shared9->GetSurfaceLevel(0,&surface));
        CHECK(d->OpenSharedResource(share,IID_PPV_ARGS(&shared)));
        D3D11_TEXTURE2D_DESC desc{};
        shared->GetDesc(&desc);
        desc.BindFlags=D3D11_BIND_RENDER_TARGET;
        desc.MiscFlags=0;
        CHECK(d->CreateTexture2D(&desc,nullptr,&target));
        CHECK(d->CreateRenderTargetView(target.Get(),nullptr,&view));
        width=w;height=h;
        return S_OK;
    }
    HRESULT upload(UINT slot,const void* bytes,UINT size) {
        if(slot>=8 || !size || size%4 || !bytes || size>160*1024*1024) return E_INVALIDARG;
        auto& value=resources[slot];
        if(!value.storage || value.capacity<size) {
            D3D11_BUFFER_DESC desc={};
            desc.ByteWidth=(size+4095u)&~4095u;
            desc.BindFlags=D3D11_BIND_SHADER_RESOURCE;
            desc.MiscFlags=D3D11_RESOURCE_MISC_BUFFER_STRUCTURED;
            desc.StructureByteStride=4;
            value.srv.Reset();value.storage.Reset();value.capacity=0;
            CHECK(d->CreateBuffer(&desc,nullptr,&value.storage));
            CHECK(d->CreateShaderResourceView(value.storage.Get(),nullptr,&value.srv));
            value.capacity=desc.ByteWidth;
        }
        D3D11_BOX box={0,0,0,size,1,1};
        ctx->UpdateSubresource(value.storage.Get(),0,&box,bytes,0,0);
        return S_OK;
    }
    HRESULT draw(UINT w,UINT h,const void* constants,UINT size) {
        if(!constants || size!=parameterBytes) return E_INVALIDARG;
        CHECK(resize(w,h));
        D3D11_VIEWPORT vp={0,0,float(w),float(h),0,1};
        ctx->RSSetViewports(1,&vp);
        ctx->UpdateSubresource(parameters.Get(),0,nullptr,constants,0,0);
        ctx->OMSetRenderTargets(1,view.GetAddressOf(),nullptr);
        ctx->VSSetShader(vertex.Get(),nullptr,0);
        ctx->PSSetShader(pixel.Get(),nullptr,0);
        ctx->PSSetConstantBuffers(0,1,parameters.GetAddressOf());
        ID3D11ShaderResourceView* inputs[8]={};
        for(int i=0;i<8;i++) inputs[i]=resources[i].srv.Get();
        ctx->PSSetShaderResources(0,8,inputs);
        ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->Draw(3,0);
        ID3D11ShaderResourceView* empty[8]={};
        ctx->PSSetShaderResources(0,8,empty);
        ctx->OMSetRenderTargets(0,nullptr,nullptr);
        return d->GetDeviceRemovedReason();
    }
    HRESULT read(int32_t* pixels,UINT count) {
        if(!target || !pixels || count!=width*height) return E_INVALIDARG;
        if(!readback) {
            D3D11_TEXTURE2D_DESC desc={};
            target->GetDesc(&desc);
            desc.Usage=D3D11_USAGE_STAGING;
            desc.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
            desc.BindFlags=0;
            CHECK(d->CreateTexture2D(&desc,nullptr,&readback));
        }
        ctx->CopyResource(readback.Get(),target.Get());
        D3D11_MAPPED_SUBRESOURCE mapped={};
        CHECK(ctx->Map(readback.Get(),0,D3D11_MAP_READ,0,&mapped));
        for(UINT y=0;y<height;y++) std::memcpy(pixels+size_t(y)*width,
            static_cast<uint8_t*>(mapped.pData)+size_t(y)*mapped.RowPitch,width*4);
        ctx->Unmap(readback.Get(),0);
        return S_OK;
    }
};
API HRESULT map_create(Device** result) {
    if(!result) return E_POINTER;
    *result=nullptr;
    Device* device=new(std::nothrow) Device();
    if(!device) return E_OUTOFMEMORY;
    HRESULT hr=device->init();
    if(FAILED(hr)) {delete device;return hr;}
    *result=device;
    return S_OK;
}
API void map_destroy(Device* device) {delete device;}
API HRESULT map_upload(Device* device,uint32_t slot,const void* data,uint32_t bytes) {
    return device ? device->upload(slot,data,bytes) : E_POINTER;
}
API HRESULT map_draw(Device* device,uint32_t w,uint32_t h,const void* frame,uint32_t bytes) {
    return device ? device->draw(w,h,frame,bytes) : E_POINTER;
}
API HRESULT map_read(Device* device,int32_t* pixels,uint32_t count) {
    return device ? device->read(pixels,count) : E_POINTER;
}
// Borrowed reference. Valid until the next resize or destroy. D3DImage holds its own COM reference.
API HRESULT map_present(Device* device,IDirect3DSurface9** surface) {
    if(!device || !surface || !device->target || !device->shared) return E_POINTER;
    device->ctx->CopyResource(device->shared.Get(),device->target.Get());
    device->ctx->Flush();
    *surface=device->surface.Get();
    return device->d->GetDeviceRemovedReason();
}
