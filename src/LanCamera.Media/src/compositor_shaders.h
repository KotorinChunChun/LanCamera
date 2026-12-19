// HLSL sources of the compositor (compiled with D3DCompile at initialisation).
// Copyright (c) 2026 KotorinChunChun. MIT License.
//
// Colour model: scene render targets hold gamma-encoded (non-linear) R'G'B' in [0,1]
// (R10G10B10A2: 10-bit precision for blending without 8-bit banding, half the bandwidth of RGBA16F). Input/output YCbCr is
// BT.709 limited range (Y 16..235, C 16..240).
#pragma once

namespace lcm::comp {

inline constexpr char kLayerShaders[] = R"HLSL(
cbuffer LayerCB : register(b0) {
    float4 dest_px;      // x, y, w, h in output pixels (integers)
    float4 src_rect;     // normalised crop of the input
    float4 rt_size;      // W, H, 1/W, 1/H
    float4 adj0;         // brightness, contrast, saturation, 1/gamma
    float4 adj1;         // cos(hue), sin(hue), opacity, border width (px, 0 = none)
    float4 taps;         // taps x, taps y, tap step x, tap step y (normalised source units)
    float4 border_color; // rgb
    float4 src_size;     // luma texture W, H, snap x, snap y (1 = align taps to texel edges)
};
Texture2D<float>  texY  : register(t0);
Texture2D<float2> texUV : register(t1);
Texture2D<float4> texPh : register(t2);
SamplerState samLinear : register(s0); // bilinear, clamp
SamplerState samTri    : register(s1); // trilinear, clamp (placeholder has mips)

struct VSOut {
    float4 pos   : SV_Position;
    float2 local : TEXCOORD0; // 0..1 across the destination rectangle
};

VSOut VSLayer(uint id : SV_VertexID) {
    float2 c = float2(id & 1, id >> 1);
    float2 px = dest_px.xy + c * dest_px.zw;
    VSOut o;
    o.pos = float4(px.x * rt_size.z * 2.0 - 1.0, 1.0 - px.y * rt_size.w * 2.0, 0.0, 1.0);
    o.local = c;
    return o;
}

float3 YccToRgbAdjusted(float y, float2 c) {
    float yl = (y * 255.0 - 16.0) / 219.0;
    float2 cc = (c * 255.0 - 128.0) / 224.0;
    yl = (yl - 0.5) * adj0.y + 0.5 + adj0.x;                    // contrast around mid grey, brightness on luma
    cc = float2(cc.x * adj1.x - cc.y * adj1.y, cc.x * adj1.y + cc.y * adj1.x) * adj0.z; // hue rotation, saturation
    float3 rgb = float3(yl + 1.5748 * cc.y,
                        yl - 0.187324 * cc.x - 0.468124 * cc.y,
                        yl + 1.8556 * cc.x);
    rgb = saturate(rgb);
    return pow(rgb, adj0.w);                                     // gamma > 1 brightens mid tones
}

float3 ApplyBorder(float3 rgb, float2 local) {
    float2 lp = local * dest_px.zw;
    float b = adj1.w;
    if (b > 0.0 && (lp.x < b || lp.y < b || lp.x > dest_px.z - b || lp.y > dest_px.w - b))
        return border_color.rgb;
    return rgb;
}

float4 PSLayer(VSOut i) : SV_Target {
    float2 s = src_rect.xy + i.local * src_rect.zw;
    int nx = (int)taps.x;
    int ny = (int)taps.y;
    float2 start = s - 0.5 * float2(taps.z * (nx - 1), taps.w * (ny - 1));
    float y = 0.0;
    float2 c = 0.0;
    [loop] for (int j = 0; j < ny; ++j) {
        [loop] for (int k = 0; k < nx; ++k) {
            float2 t = start + float2(k * taps.z, j * taps.w);
            // When reducing by >= 2, each tap is moved to the nearest texel edge of its plane so
            // the bilinear fetch is an exact 2x2 box average (no phase-dependent aliasing).
            float2 ty = lerp(t, round(t * src_size.xy) / src_size.xy, src_size.zw);
            float2 tc = lerp(t, round(t * src_size.xy * 0.5) / (src_size.xy * 0.5), src_size.zw);
            y += texY.SampleLevel(samLinear, ty, 0);
            c += texUV.SampleLevel(samLinear, tc, 0);
        }
    }
    float inv = 1.0 / (float)(nx * ny);
    float3 rgb = YccToRgbAdjusted(y * inv, c * inv);
    return float4(ApplyBorder(rgb, i.local), adj1.z);
}

float4 PSPlaceholder(VSOut i) : SV_Target {
    float3 rgb = texPh.Sample(samTri, i.local).rgb;
    return float4(ApplyBorder(rgb, i.local), adj1.z);
}
)HLSL";

// Output conversion: compute shaders write the final image straight into a raw buffer laid out
// exactly like the destination (lcm::Frame NV12 with its stride, or tightly packed BGRA), so the
// readback is one linear buffer copy instead of untiling render-target textures.
inline constexpr char kOutputShaders[] = R"HLSL(
cbuffer OutCB : register(b0) {
    float4 mixp; // mix, unused, 1/W, 1/H
    uint4 dims;  // W, H, row pitch in bytes, byte offset of the UV plane
};
Texture2D<float4> sceneA : register(t0);
Texture2D<float4> sceneB : register(t1);
SamplerState samLinear : register(s0);
RWByteAddressBuffer outBuf : register(u0);

static const float3 kLuma = float3(0.2126, 0.7152, 0.0722);

float3 Px(int2 p) {
    p = min(p, int2(dims.xy) - 1);
    return saturate(lerp(sceneA.Load(int3(p, 0)).rgb, sceneB.Load(int3(p, 0)).rgb, mixp.x));
}

uint Byte(float v) { return (uint)(saturate(v) * 255.0 + 0.5); }

// One thread = 4 luma bytes of a row (rows are padded to the pitch).
[numthreads(16, 8, 1)]
void CSY(uint3 id : SV_DispatchThreadID) {
    uint x = id.x * 4;
    if (x >= dims.z || id.y >= dims.y) return;
    uint packed = 0;
    [unroll] for (uint k = 0; k < 4; ++k)
        packed |= Byte((16.0 + 219.0 * dot(Px(int2(x + k, id.y)), kLuma)) / 255.0) << (8 * k);
    outBuf.Store(id.y * dims.z + x, packed);
}

// One thread = 2 chroma samples (Cb Cr Cb Cr). Chroma (i, j) covers full-resolution pixels
// 2i..2i+1 x 2j..2j+1; bilinear sampling at their shared corner is the exact 2x2 average.
[numthreads(16, 8, 1)]
void CSUV(uint3 id : SV_DispatchThreadID) {
    uint cx = id.x * 2;
    if (cx * 2 >= dims.z || id.y >= dims.y / 2) return;
    uint packed = 0;
    [unroll] for (uint k = 0; k < 2; ++k) {
        float2 t = float2((cx + k) * 2 + 1, id.y * 2 + 1) * mixp.zw;
        float3 c = saturate(lerp(sceneA.SampleLevel(samLinear, t, 0).rgb, sceneB.SampleLevel(samLinear, t, 0).rgb, mixp.x));
        float yl = dot(c, kLuma);
        float cb = (128.0 + 224.0 * (c.b - yl) / 1.8556) / 255.0;
        float cr = (128.0 + 224.0 * (c.r - yl) / 1.5748) / 255.0;
        packed |= (Byte(cb) | (Byte(cr) << 8)) << (16 * k);
    }
    outBuf.Store(dims.w + id.y * dims.z + cx * 2, packed);
}

// One thread = 1 BGRA pixel.
[numthreads(16, 8, 1)]
void CSBGRA(uint3 id : SV_DispatchThreadID) {
    if (id.x >= dims.x || id.y >= dims.y) return;
    float3 c = Px(int2(id.xy));
    outBuf.Store(id.y * dims.z + id.x * 4, Byte(c.b) | (Byte(c.g) << 8) | (Byte(c.r) << 16) | (255u << 24));
}
)HLSL";

} // namespace lcm::comp
