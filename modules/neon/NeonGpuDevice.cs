using System.Runtime.InteropServices;
using System.Text;

namespace LiquidNook.Modules.Neon;

/// <summary>
/// 16-byte aligned HLSL constant buffer (96 bytes = 6 x float4) passed to the GPU Neon Rope Light shader.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NeonShaderConstants
{
    // float4 #0: Physical monitor dimensions and this strip's physical origin inside the monitor
    public float MonW;
    public float MonH;
    public float StripOriginX;
    public float StripOriginY;

    // float4 #1: Strip depth & continuous Rounded-Box SDF tube geometry
    public float StripDepth;
    public float TubeInset;
    public float CornerRadius;
    public float CoreHalfW;

    // float4 #2: Glow spread & dynamic intensities
    public float GlowSpread;
    public float CoreIntensity;
    public float HaloIntensity;
    public float GlobalOpacity;

    // float4 #3: Dual-Tone Color A (0..1) + 2D linear gradient direction X
    public float ColorAR;
    public float ColorAG;
    public float ColorAB;
    public float GradDirX;

    // float4 #4: Dual-Tone Color B (0..1) + 2D linear gradient direction Y
    public float ColorBR;
    public float ColorBG;
    public float ColorBB;
    public float GradDirY;

    // float4 #5: Core tint ratio, single-color flag, and per-monitor DPI scale
    public float CoreTint;
    public float IsSingleColor;
    public float DpiScale;
    public float Pad1;
}

/// <summary>
/// Hardware-accelerated Direct3D 11 + HLSL Pixel Shader + DirectComposition GPU engine for modules/neon.
/// Zero external NuGet dependencies — talks directly to Windows native d3d11.dll, dxgi.dll, dcomp.dll,
/// and d3dcompiler_47.dll via zero-allocation COM vtable calls.
///
/// Renders a true glowing neon rope light using:
///   - Continuous monitor-space Rounded-Box SDF (single tube path, zero opaque outer plastic strip)
///   - Analytical Gaussian-convolved strokes (exact erf integral) + exponential atmospheric falloff + 2D corner pooling
///   - Soft-edge White-Hot Core (3-4px width, 1.5-2.5px Gaussian blur, lightly tinted white)
///   - 3 Hyper-Saturated Glow Tiers stacked via 32-bit float HDR Additive + Screen blending + 4x4 Bayer dithering
///   - Premultiplied BGRA DirectComposition presentation directly to Windows DWM (0% CPU in static mode).
/// </summary>
internal sealed unsafe class NeonGpuDevice : IDisposable
{
    private const int D3D_DRIVER_TYPE_HARDWARE = 1;
    private const int D3D_DRIVER_TYPE_WARP = 5;
    private const uint D3D11_CREATE_DEVICE_SINGLETHREADED = 0x1;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D_FEATURE_LEVEL_11_0 = 0xb000;
    private const uint D3D_FEATURE_LEVEL_10_1 = 0xa100;
    private const uint D3D_FEATURE_LEVEL_10_0 = 0xa000;

    private const uint D3D11_USAGE_DYNAMIC = 2;
    private const uint D3D11_BIND_CONSTANT_BUFFER = 0x4;
    private const uint D3D11_CPU_ACCESS_WRITE = 0x10000;
    private const uint D3D11_MAP_WRITE_DISCARD = 4;
    private const uint D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST = 4;
    private const uint D3DCOMPILE_OPTIMIZATION_LEVEL3 = 1u << 15;

    public const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
    public const uint DXGI_USAGE_RENDER_TARGET_OUTPUT = 0x20;
    public const uint DXGI_SCALING_STRETCH = 0;
    public const uint DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL = 3;
    public const uint DXGI_ALPHA_MODE_PREMULTIPLIED = 1;

    public const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
    public const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);

    // Exact Windows SDK COM IIDs (verified against Windows Kits 10.0.26100.0 headers)
    private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IID_IDXGIFactory2 = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
    public static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IID_IDCompositionDevice = new("C37EA93A-E7AA-450D-B16F-9746CB0407F3");

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_BUFFER_DESC
    {
        public uint ByteWidth;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
        public uint StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_VIEWPORT
    {
        public float TopLeftX;
        public float TopLeftY;
        public float Width;
        public float Height;
        public float MinDepth;
        public float MaxDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public void* pData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_SAMPLE_DESC
    {
        public uint Count;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_SWAP_CHAIN_DESC1
    {
        public uint Width;
        public uint Height;
        public uint Format;
        public int Stereo;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint BufferUsage;
        public uint BufferCount;
        public uint Scaling;
        public uint SwapEffect;
        public uint AlphaMode;
        public uint Flags;
    }

    [DllImport("d3d11.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int D3D11CreateDevice(
        void* pAdapter,
        int driverType,
        IntPtr software,
        uint flags,
        uint* pFeatureLevels,
        uint featureLevelsCount,
        uint sdkVersion,
        out void* ppDevice,
        out uint pFeatureLevel,
        out void* ppImmediateContext);

    [DllImport("dcomp.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int DCompositionCreateDevice(
        void* dxgiDevice,
        Guid* iid,
        out void* dcompositionDevice);

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int D3DCompile(
        byte* pSrcData,
        nuint srcDataSize,
        byte* pSourceName,
        void* pDefines,
        void* pInclude,
        byte* pEntrypoint,
        byte* pTarget,
        uint flags1,
        uint flags2,
        out void* ppCode,
        out void* ppErrorMsgs);

    // =========================================================================
    // HLSL Shader Source: Monitor-Space Rounded-Box SDF + Exact Gaussian/Exponential
    // 3-Tier Hyper-Saturated Neon Glow + Soft-Edge White-Hot Core + Additive HDR Bloom
    // =========================================================================
    private const string HlslShaderSource = """
cbuffer NeonParams : register(b0)
{
    float4 gMonitorAndOrigin;  // x=MonW, y=MonH, z=StripOriginX, w=StripOriginY
    float4 gGeometry;          // x=StripDepth, y=TubeWidth, z=CornerRadius, w=CoreHalfW
    float4 gIntensity;         // x=GlowSpread, y=CoreIntensity, z=HaloIntensity, w=GlobalOpacity
    float4 gColorADirX;        // rgb=ColorA, w=GradDirX
    float4 gColorBDirY;        // rgb=ColorB, w=GradDirY
    float4 gMisc;              // x=CoreTint, y=IsSingleColor, z=DpiScale, w=pad
};

struct VSOut
{
    float4 Pos : SV_Position;
};

VSOut VSMain(uint vid : SV_VertexID)
{
    VSOut o;
    // Clockwise fullscreen triangle in D3D NDC (zero vertex buffer needed)
    float2 pos = float2((vid == 2) ? 3.0 : -1.0, (vid == 1) ? 3.0 : -1.0);
    o.Pos = float4(pos, 0.0, 1.0);
    return o;
}

// C-infinity smooth maximum (eliminates 45-degree Mach-band miter crease deep inside corners)
float smax(float a, float b, float k)
{
    float h = max(k - abs(a - b), 0.0) / max(k, 0.0001);
    return max(a, b) + h * h * k * 0.25;
}

// Signed Distance Field for a continuous rounded rectangle (Inigo Quilez)
float sdRoundedBox(float2 p, float2 b, float r)
{
    float2 q = abs(p) - b + r;
    return min(max(q.x, q.y), 0.0) + length(max(q, 0.0)) - r;
}

// Smooth-interior Rounded-Box SDF for wide glow layers (rounds out the internal 45-deg bevel crease!)
float sdRoundedBoxSmoothGlow(float2 p, float2 b, float r, float smoothK)
{
    float2 q = abs(p) - b + r;
    float inside = min(smax(q.x, q.y, smoothK), 0.0);
    float outside = length(max(q, 0.0));
    return inside + outside - r;
}

// Exact C1-continuous inward distance whose iso-contours at ALL depths d >= 0 remain
// rounded rectangles with the exact same corner radius `r` as the LED inner curve.
// Eliminates the 90-degree sharp square inner glow corner completely!
float concentricRoundedInwardDist(float2 pc, float2 halfInner, float r)
{
    float2 u = halfInner - abs(pc);
    float diff = abs(u.x - u.y);
    if (r <= 0.001 || diff >= r)
    {
        return max(0.0, min(u.x, u.y));
    }
    float disc = max(0.0, 2.0 * r * r - diff * diff);
    return max(0.0, 0.5 * (u.x + u.y + sqrt(disc)) - r);
}

// High-precision Abramowitz & Stegun 7.1.26 error function (max error < 1.5e-7)
float erfApprox(float x)
{
    float s = (x < 0.0) ? -1.0 : 1.0;
    float ax = abs(x);
    float t = 1.0 / (1.0 + 0.3275911 * ax);
    float y = 1.0 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * exp(-ax * ax);
    return s * y;
}

// Exact analytical Gaussian blur of a stroke of half-width `halfW` with std-dev `sigma`, normalized to 1.0 at d=0
float gaussianStroke(float d, float halfW, float sigma)
{
    float invSqrt2Sigma = 0.70710678118 / max(sigma, 0.25);
    float raw = 0.5 * (erfApprox((halfW - d) * invSqrt2Sigma) + erfApprox((halfW + d) * invSqrt2Sigma));
    float peak = erfApprox(halfW * invSqrt2Sigma);
    return saturate(raw / max(peak, 0.0001));
}

// Smooth knee limiter for organic 2D corner light pooling without harsh clamping
float softKnee(float v, float maxVal)
{
    if (v <= 1.0) return v;
    float excess = v - 1.0;
    float headroom = max(0.01, maxVal - 1.0);
    return 1.0 + headroom * (excess / (excess + headroom));
}

// Preserves the exact System Monitor Liquid Glass colors (e.g. CPU #22D3EE->#60A5FA, RAM #A855F7->#F472B6)
// without crushing pastel-vivid channels into harsh raw RGB; gently lifts very dark custom Hex inputs so they still glow.
float3 prepareGlassNeonColor(float3 rgb, out float chromaAmount)
{
    float mx = max(rgb.r, max(rgb.g, rgb.b));
    float mn = min(rgb.r, min(rgb.g, rgb.b));
    float d = mx - mn;

    chromaAmount = saturate((d - 0.025) * 6.0);
    if (d < 0.0005)
    {
        return float3(0.92, 0.97, 1.0);
    }

    // Keep original hue & luminous character intact; only lift dark custom colors so peak >= 0.92
    float3 lifted = rgb;
    if (mx > 0.04 && mx < 0.92)
    {
        lifted = saturate(rgb * (0.92 / mx));
    }

    // Subtle +12% vibrancy polish for slightly muted custom hexes while leaving System Monitor colors pure
    float3 pureHue = saturate((rgb - mn) / d);
    return lerp(lifted, pureHue, 0.12 * chromaAmount);
}

// Slightly richer, deeper saturation for the soft colored halo/spill around the tube (matches GlassRingGauge._glowArc + WaveGlowPath)
float3 enrichHaloColor(float3 baseCol, float chromaAmount)
{
    float mx = max(baseCol.r, max(baseCol.g, baseCol.b));
    float mn = min(baseCol.r, min(baseCol.g, baseCol.b));
    float d = mx - mn;
    if (d < 0.001) return baseCol;

    float3 pureHue = saturate((baseCol - mn) / d);
    float3 enriched = lerp(baseCol, pureHue, 0.32 * chromaAmount);
    float ePeak = max(enriched.r, max(enriched.g, enriched.b));
    return enriched * (max(mx, 0.94) / max(ePeak, 0.001));
}

// 4x4 Bayer ordered dither in [-0.5, +0.5) to eliminate 8-bit banding across wide ambient glow tails
float bayer4x4(float2 px)
{
    int x = ((int)px.x) & 3;
    int y = ((int)px.y) & 3;
    int idx = (y << 2) | x;
    static const float m[16] = {
         0.0,  8.0,  2.0, 10.0,
        12.0,  4.0, 14.0,  6.0,
         3.0, 11.0,  1.0,  9.0,
        15.0,  7.0, 13.0,  5.0
    };
    return (m[idx] / 16.0) - 0.5;
}

float4 PSMain(VSOut input) : SV_Target
{
    float monW = gMonitorAndOrigin.x;
    float monH = gMonitorAndOrigin.y;
    float2 p = gMonitorAndOrigin.zw + input.Pos.xy;

    float stripDepth = gGeometry.x;
    float tubeWidth  = max(1.5, gGeometry.y);
    float cornerR    = gGeometry.z;
    float coreHalfW  = gGeometry.w;

    float glowSpread = gIntensity.x;
    float coreInt    = gIntensity.y;
    float haloInt    = gIntensity.z;
    float globalOp   = gIntensity.w;
    float dpiScale   = max(1.0, gMisc.z);

    // 1) Exact EvenOdd geometry: Outer Square (0px flush to monitor bounds) - Inner Rounded (CornerRadius)
    //    sdInner == 0 : exact smooth anti-aliased inner rounded curve at all 4 corners (100% symmetric)
    //    sdInner >  0 : outer rim + 4 outer corner pockets extending flush to 0px square screen corners
    //    sdInner <  0 : interior desktop/window area receiving soft inward glow
    float2 halfMon = float2(monW, monH) * 0.5;
    float2 pc = p - halfMon;
    float2 halfInner = max(halfMon - tubeWidth, float2(1.0, 1.0));
    float r = clamp(cornerR, 0.0, min(halfInner.x, halfInner.y));

    float sdInner = sdRoundedBox(pc, halfInner, r);
    float dRim = abs(sdInner);
    float dIn = max(0.0, -sdInner);

    // Smooth boundary taper near the inner edge of the overlay strip so zero cutoff line ever appears
    float distFromEdge = min(min(p.x, monW - p.x), min(p.y, monH - p.y));
    float fadeStart = stripDepth * 0.76;
    float edgeFade = 1.0 - smoothstep(fadeStart, stripDepth - 0.5, distFromEdge);
    if (edgeFade <= 0.0002)
    {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    // Sub-pixel smooth anti-aliasing mask for the Outer Square - Inner Rounded solid fill (1.0 outside curve -> 0px)
    float outerFillMask = smoothstep(-0.65, 0.65, sdInner);

    // 2) Gentle, seamless corner-zone glow control:
    //    Keeps the glow smooth and continuous around all 4 corners (ZERO dark cavity!) while lightly
    //    taming excessive bloom over the maximized window X button.
    float dxEdge = min(p.x, monW - p.x);
    float dyEdge = min(p.y, monH - p.y);
    float cornerFactor = (1.0 - smoothstep(14.0 * dpiScale, 92.0 * dpiScale, dxEdge))
                       * (1.0 - smoothstep(14.0 * dpiScale, 92.0 * dpiScale, dyEdge));
    float cornerSpreadScale  = lerp(1.0, 0.86, cornerFactor);
    float cornerOpacityScale = lerp(1.0, 0.88, cornerFactor);

    // 3) System Monitor Liquid Glass glow layers synchronized to the exact same `r = CornerRadius`:
    //    Uses concentricRoundedInwardDist so EVERY glow layer (Tight / Mid / Ambient) curves smoothly
    //    following the rounded LED corner instead of collapsing into a sharp 90-degree square inside corners!
    float spreadDip = glowSpread / dpiScale;
    float uSpread = saturate((spreadDip - 12.0) / 28.0);
    float bassExtra = max(0.0, (spreadDip - 40.0) / 16.0);
    float sScale = lerp(0.70, 1.30, uSpread) * (1.0 + bassExtra * 0.25) * dpiScale;

    // Concentric rounded-corner inward distance (exact C1 smooth curve matching LED radius `r` at ALL depths!)
    float dCurvedIn = (sdInner < 0.0) ? concentricRoundedInwardDist(pc, halfInner, r) : 0.0;

    float invCornerSpread = 1.0 / max(cornerSpreadScale, 0.5);
    float dGlowIn = dCurvedIn * invCornerSpread;
    float dHugIn = dGlowIn;
    float dMidIn = dGlowIn;
    float dAmbIn = dGlowIn;

    // Soft curved white-tinted luminous core gliding along the exact inner rounded edge `sdInner == 0`
    // Scales proportionally across the entire NeonThickness slider (2.0px slim -> 3.5px balanced -> 6.0px bold)
    // so the curved corner thickness matches the straight LED edges 1:1 with zero hardcoded floor clamp!
    float coreDip = max(1.5, tubeWidth / dpiScale);
    float coreNorm = saturate((coreDip - 2.0) / 4.0); // 0.0 at 2.0px, 0.375 at 3.5px, 1.0 at 6.0px
    float coreRidgeHalfW = lerp(0.55, 2.35, coreNorm) * dpiScale;
    float coreSigma      = lerp(0.95, 2.20, coreNorm) * dpiScale;
    float wCore = 0.68 * gaussianStroke(dRim, coreRidgeHalfW, coreSigma) * edgeFade;

    // Inward Glow Tier 1 — Tight Hugging Halo (scales cleanly with LED thickness & glow spread around corners!)
    float hugHalfW = lerp(2.2, 6.6, coreNorm) * lerp(0.86, 1.14, uSpread) * dpiScale;
    float hugSigma = lerp(2.8, 5.8, coreNorm) * lerp(0.88, 1.18, uSpread) * (1.0 + bassExtra * 0.20) * dpiScale;
    float wHug = 0.68 * cornerOpacityScale * gaussianStroke(dHugIn, hugHalfW, hugSigma) * edgeFade;

    // Inward Glow Tier 2 — Mid Diffused Neon Aura (lush concentric rounded glow, subtly responsive to thickness)
    float thickGlowScale = lerp(0.84, 1.18, coreNorm);
    float midHalfW = 10.0 * sScale * thickGlowScale;
    float midSigma = 12.0 * sScale * thickGlowScale;
    float wMid = 0.46 * cornerOpacityScale * gaussianStroke(dMidIn, midHalfW, midSigma) * edgeFade;

    // Inward Glow Tier 3 — Wide Atmospheric Ambient Spill (concentric rounded falloff to exact 0)
    float ambHalfW = 19.5 * sScale * lerp(0.90, 1.12, coreNorm);
    float ambSigma = 22.5 * sScale * lerp(0.90, 1.12, coreNorm);
    float expTail = exp(-dAmbIn / max(8.0, 21.0 * sScale));
    float wAmb = 0.21 * cornerOpacityScale * (0.72 * gaussianStroke(dAmbIn, ambHalfW, ambSigma) + 0.28 * expTail) * edgeFade;

    if (outerFillMask <= 0.0004 && (wAmb + wMid + wHug + wCore) <= 0.0004)
    {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    // 4) Faithful Dual-Tone Luxury Gradient (synced with System Monitor CPU/RAM palette)
    float chromaA;
    float3 colA = prepareGlassNeonColor(gColorADirX.rgb, chromaA);
    float3 colMain;
    float chromaAmount;

    if (gMisc.y > 0.5)
    {
        colMain = colA;
        chromaAmount = chromaA;
    }
    else
    {
        float chromaB;
        float3 colB = prepareGlassNeonColor(gColorBDirY.rgb, chromaB);

        float nx = (p.x / max(monW - 1.0, 1.0)) * 2.0 - 1.0;
        float ny = (p.y / max(monH - 1.0, 1.0)) * 2.0 - 1.0;
        float proj = nx * gColorADirX.w + ny * gColorBDirY.w;
        float uGrad = saturate(0.5 + 0.5 * (proj / 1.12));
        float mixT = uGrad * uGrad * (3.0 - 2.0 * uGrad);

        colMain = lerp(colA, colB, mixT);
        chromaAmount = lerp(chromaA, chromaB, mixT);
    }

    float3 colHalo = enrichHaloColor(colMain, chromaAmount);
    float3 colCore = lerp(colMain, float3(1.0, 1.0, 1.0), 0.62);

    // 5) Seamless Outer Square Corner Fill (`sdInner >= 0`):
    //    Stays vibrant & rich all the way to the 0px square corner (NEVER muddy olive/brown!)
    //    smoothly warming/deepening gently from the bright inner arc to the 0px corner tip.
    float maxCornerOut = max(tubeWidth + r * 0.41421356, tubeWidth + 2.0 * dpiScale);
    float outT = saturate(max(0.0, sdInner) / maxCornerOut);
    float outDepth = smoothstep(0.0, 1.0, outT);
    float3 colCornerRich = colHalo * 0.85;
    float3 outerBodyRgb = lerp(colMain, colCornerRich, outDepth);

    // 6) Inward Screen + Additive Glow compositing (velvety same-tone light over desktop/apps)
    float hInt = haloInt;
    float cInt = coreInt;

    float3 eAmb = saturate(colHalo * (wAmb * hInt));
    float3 eMid = saturate(colHalo * (wMid * hInt));
    float3 eHug = saturate(colHalo * (wHug * hInt));

    float3 glowCol = 1.0 - (1.0 - eAmb) * (1.0 - eMid);
    glowCol = 1.0 - (1.0 - glowCol) * (1.0 - eHug);
    glowCol = saturate(lerp(glowCol, min(1.0, eAmb + eMid + eHug), 0.35));

    // Blend smoothly across the anti-aliased inner rounded edge:
    //   - Outside curve (outerFillMask = 1): 100% solid outerBodyRgb flush to 0px square corner
    //   - Inside screen (outerFillMask = 0): pure translucent luminous glowCol
    float3 baseRgb = lerp(glowCol, outerBodyRgb, outerFillMask);

    // Overlay the soft Gaussian-blurred white-tinted curved core right along the rounded inner rim
    float coreW = saturate(wCore * cInt * (0.82 + gMisc.x * 1.6));
    float3 outRgb = 1.0 - (1.0 - baseRgb) * (1.0 - colCore * coreW);
    outRgb = saturate(outRgb);

    // 7) Premultiplied BGRA output:
    //    - Outer bezel & 4 corners (outerFillMask = 1) stay 100% solid (alpha = globalOp) to 0px
    //    - Inward glow uses Screen-emulated premultiplied alpha + 4x4 Bayer dithering (zero banding)
    float glowAlpha = max(outRgb.r, max(outRgb.g, outRgb.b));
    float rawAlpha = max(outerFillMask, glowAlpha);
    float outAlpha = rawAlpha * globalOp;
    // In the solid outer zone, premultiply color by outAlpha; in the pure glow zone, outRgb is already emission-weighted
    float3 premulRgb = lerp(outRgb * globalOp, outRgb * outAlpha, outerFillMask);

    if (outAlpha > 0.0005 && outerFillMask < 0.05 && coreW < 0.35)
    {
        float d = bayer4x4(input.Pos.xy) / 255.0;
        outAlpha = saturate(outAlpha + d);
        premulRgb = saturate(premulRgb + d * 0.55);
    }

    outAlpha = saturate(outAlpha);
    premulRgb = min(saturate(premulRgb), outAlpha.xxx);
    return float4(premulRgb, outAlpha);
}
""";

    private void* _d3dDevice;
    private void* _d3dContext;
    private void* _dxgiDevice;
    private void* _dxgiFactory2;
    private void* _dcompDevice;
    private void* _vertexShader;
    private void* _pixelShader;
    private void* _constantBuffer;
    private bool _disposed;

    public bool IsValid => !_disposed && _d3dDevice != null && _d3dContext != null && _dxgiFactory2 != null && _dcompDevice != null && _pixelShader != null;
    public bool IsHardwareAccelerated { get; private set; }
    public string? LastError { get; private set; }

    private NeonGpuDevice()
    {
    }

    public static NeonGpuDevice? TryCreate(out string? error)
    {
        var dev = new NeonGpuDevice();
        if (dev.Initialize())
        {
            error = null;
            return dev;
        }
        error = dev.LastError;
        dev.Dispose();
        return null;
    }

    private bool Initialize()
    {
        try
        {
            uint* levels = stackalloc uint[3] { D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1, D3D_FEATURE_LEVEL_10_0 };
            const uint flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_SINGLETHREADED;

            int hr = D3D11CreateDevice(
                null,
                D3D_DRIVER_TYPE_HARDWARE,
                IntPtr.Zero,
                flags,
                levels,
                3,
                D3D11_SDK_VERSION,
                out _d3dDevice,
                out _,
                out _d3dContext);

            if (hr >= 0 && _d3dDevice != null)
            {
                IsHardwareAccelerated = true;
            }
            else
            {
                hr = D3D11CreateDevice(
                    null,
                    D3D_DRIVER_TYPE_WARP,
                    IntPtr.Zero,
                    flags,
                    levels,
                    3,
                    D3D11_SDK_VERSION,
                    out _d3dDevice,
                    out _,
                    out _d3dContext);

                if (hr < 0 || _d3dDevice == null)
                {
                    LastError = $"D3D11CreateDevice failed: 0x{hr:X8}";
                    return false;
                }
                IsHardwareAccelerated = false;
            }

            // QueryInterface -> IDXGIDevice
            Guid iidDxgiDev = IID_IDXGIDevice;
            hr = QueryInterface(_d3dDevice, &iidDxgiDev, out _dxgiDevice);
            if (hr < 0 || _dxgiDevice == null)
            {
                LastError = $"QI(IDXGIDevice) failed: 0x{hr:X8}";
                return false;
            }

            // IDXGIDevice::GetAdapter (slot 7) -> IDXGIAdapter::GetParent (slot 6) -> IDXGIFactory2
            void* adapter = null;
            hr = ((delegate* unmanaged[Stdcall]<void*, void**, int>)Vtbl(_dxgiDevice)[7])(_dxgiDevice, &adapter);
            if (hr < 0 || adapter == null)
            {
                LastError = $"IDXGIDevice::GetAdapter failed: 0x{hr:X8}";
                return false;
            }

            try
            {
                Guid iidFactory2 = IID_IDXGIFactory2;
                void* factory2 = null;
                hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)Vtbl(adapter)[6])(adapter, &iidFactory2, &factory2);
                _dxgiFactory2 = factory2;
                if (hr < 0 || _dxgiFactory2 == null)
                {
                    LastError = $"IDXGIAdapter::GetParent(IDXGIFactory2) failed: 0x{hr:X8}";
                    return false;
                }
            }
            finally
            {
                ComRelease(ref adapter);
            }

            // DirectComposition device bound to our IDXGIDevice
            Guid iidDcomp = IID_IDCompositionDevice;
            hr = DCompositionCreateDevice(_dxgiDevice, &iidDcomp, out _dcompDevice);
            if (hr < 0 || _dcompDevice == null)
            {
                LastError = $"DCompositionCreateDevice failed: 0x{hr:X8}";
                return false;
            }

            // Compile embedded HLSL Vertex & Pixel Shaders
            if (!CompileAndCreateShaders())
                return false;

            // Create dynamic 96-byte constant buffer
            var cbDesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)Marshal.SizeOf<NeonShaderConstants>(),
                Usage = D3D11_USAGE_DYNAMIC,
                BindFlags = D3D11_BIND_CONSTANT_BUFFER,
                CPUAccessFlags = D3D11_CPU_ACCESS_WRITE,
                MiscFlags = 0,
                StructureByteStride = 0
            };

            void* cb = null;
            hr = ((delegate* unmanaged[Stdcall]<void*, D3D11_BUFFER_DESC*, void*, void**, int>)Vtbl(_d3dDevice)[3])(
                _d3dDevice, &cbDesc, null, &cb);
            _constantBuffer = cb;
            if (hr < 0 || _constantBuffer == null)
            {
                LastError = $"ID3D11Device::CreateBuffer failed: 0x{hr:X8}";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }

    private bool CompileAndCreateShaders()
    {
        byte[] srcBytes = Encoding.UTF8.GetBytes(HlslShaderSource);
        byte[] vsEntry = Encoding.ASCII.GetBytes("VSMain\0");
        byte[] psEntry = Encoding.ASCII.GetBytes("PSMain\0");
        byte[] vsTarget = Encoding.ASCII.GetBytes("vs_4_0\0");
        byte[] psTarget = Encoding.ASCII.GetBytes("ps_4_0\0");

        void* vsBlob = null;
        void* psBlob = null;
        void* errBlob = null;

        try
        {
            fixed (byte* pSrc = srcBytes)
            fixed (byte* pVsEntry = vsEntry)
            fixed (byte* pPsEntry = psEntry)
            fixed (byte* pVsTarget = vsTarget)
            fixed (byte* pPsTarget = psTarget)
            {
                int hr = D3DCompile(
                    pSrc, (nuint)srcBytes.Length, null, null, null,
                    pVsEntry, pVsTarget, D3DCOMPILE_OPTIMIZATION_LEVEL3, 0,
                    out vsBlob, out errBlob);
                if (hr < 0 || vsBlob == null)
                {
                    LastError = $"VS compile failed (0x{hr:X8}): {ReadBlobString(errBlob)}";
                    return false;
                }
                ComRelease(ref errBlob);

                hr = D3DCompile(
                    pSrc, (nuint)srcBytes.Length, null, null, null,
                    pPsEntry, pPsTarget, D3DCOMPILE_OPTIMIZATION_LEVEL3, 0,
                    out psBlob, out errBlob);
                if (hr < 0 || psBlob == null)
                {
                    LastError = $"PS compile failed (0x{hr:X8}): {ReadBlobString(errBlob)}";
                    return false;
                }
                ComRelease(ref errBlob);
            }

            void* vsPtr = GetBlobPointer(vsBlob);
            nuint vsLen = GetBlobSize(vsBlob);
            void* vs = null;
            int hrVs = ((delegate* unmanaged[Stdcall]<void*, void*, nuint, void*, void**, int>)Vtbl(_d3dDevice)[12])(
                _d3dDevice, vsPtr, vsLen, null, &vs);
            _vertexShader = vs;
            if (hrVs < 0 || _vertexShader == null)
            {
                LastError = $"CreateVertexShader failed: 0x{hrVs:X8}";
                return false;
            }

            void* psPtr = GetBlobPointer(psBlob);
            nuint psLen = GetBlobSize(psBlob);
            void* ps = null;
            int hrPs = ((delegate* unmanaged[Stdcall]<void*, void*, nuint, void*, void**, int>)Vtbl(_d3dDevice)[15])(
                _d3dDevice, psPtr, psLen, null, &ps);
            _pixelShader = ps;
            if (hrPs < 0 || _pixelShader == null)
            {
                LastError = $"CreatePixelShader failed: 0x{hrPs:X8}";
                return false;
            }

            return true;
        }
        finally
        {
            ComRelease(ref errBlob);
            ComRelease(ref vsBlob);
            ComRelease(ref psBlob);
        }
    }

    public int CreateSwapChainForComposition(int width, int height, out void* swapChain)
    {
        swapChain = null;
        if (!IsValid) return unchecked((int)0x80004005);

        var desc = new DXGI_SWAP_CHAIN_DESC1
        {
            Width = (uint)Math.Max(1, width),
            Height = (uint)Math.Max(1, height),
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            Stereo = 0,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
            BufferCount = 2,
            Scaling = DXGI_SCALING_STRETCH,
            SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,
            AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED,
            Flags = 0
        };

        // IDXGIFactory2::CreateSwapChainForComposition (slot 24)
        void* sc = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, void*, DXGI_SWAP_CHAIN_DESC1*, void*, void**, int>)Vtbl(_dxgiFactory2)[24])(
            _dxgiFactory2, _d3dDevice, &desc, null, &sc);
        swapChain = sc;
        return hr;
    }

    public int CreateRenderTargetViewForSwapChain(void* swapChain, out void* rtv)
    {
        rtv = null;
        if (!IsValid || swapChain == null) return unchecked((int)0x80004005);

        Guid iidTex2D = IID_ID3D11Texture2D;
        void* backBuffer = null;

        // IDXGISwapChain::GetBuffer (slot 9)
        int hr = ((delegate* unmanaged[Stdcall]<void*, uint, Guid*, void**, int>)Vtbl(swapChain)[9])(
            swapChain, 0, &iidTex2D, &backBuffer);
        if (hr < 0 || backBuffer == null)
            return hr;

        try
        {
            // ID3D11Device::CreateRenderTargetView (slot 9)
            void* view = null;
            int hrRtv = ((delegate* unmanaged[Stdcall]<void*, void*, void*, void**, int>)Vtbl(_d3dDevice)[9])(
                _d3dDevice, backBuffer, null, &view);
            rtv = view;
            return hrRtv;
        }
        finally
        {
            ComRelease(ref backBuffer);
        }
    }

    public int BindSwapChainToHwnd(IntPtr hwnd, void* swapChain, out void* target, out void* visual)
    {
        target = null;
        visual = null;
        if (!IsValid || hwnd == IntPtr.Zero || swapChain == null) return unchecked((int)0x80004005);

        // IDCompositionDevice::CreateTargetForHwnd (slot 6)
        void* t = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, IntPtr, int, void**, int>)Vtbl(_dcompDevice)[6])(
            _dcompDevice, hwnd, 1 /* topmost */, &t);
        target = t;
        if (hr < 0 || target == null) return hr;

        // IDCompositionDevice::CreateVisual (slot 7)
        void* v = null;
        hr = ((delegate* unmanaged[Stdcall]<void*, void**, int>)Vtbl(_dcompDevice)[7])(
            _dcompDevice, &v);
        visual = v;
        if (hr < 0 || visual == null)
        {
            ComRelease(ref target);
            return hr;
        }

        // IDCompositionVisual::SetContent (slot 15)
        hr = ((delegate* unmanaged[Stdcall]<void*, void*, int>)Vtbl(visual)[15])(visual, swapChain);
        if (hr < 0)
        {
            ComRelease(ref visual);
            ComRelease(ref target);
            return hr;
        }

        // IDCompositionTarget::SetRoot (slot 3)
        hr = ((delegate* unmanaged[Stdcall]<void*, void*, int>)Vtbl(target)[3])(target, visual);
        if (hr < 0)
        {
            ComRelease(ref visual);
            ComRelease(ref target);
            return hr;
        }

        return 0;
    }

    public int CommitComposition()
    {
        if (!IsValid) return unchecked((int)0x80004005);
        // IDCompositionDevice::Commit (slot 3)
        return ((delegate* unmanaged[Stdcall]<void*, int>)Vtbl(_dcompDevice)[3])(_dcompDevice);
    }

    /// <summary>
    /// Executes the HLSL Neon Rope Light shader on the GPU for one strip render target
    /// and presents the swapchain backbuffer directly to DWM via DirectComposition.
    /// </summary>
    public int DrawAndPresentStrip(void* rtv, void* swapChain, int width, int height, in NeonShaderConstants constants)
    {
        if (!IsValid || rtv == null || swapChain == null) return unchecked((int)0x80004005);

        // 1) Upload 96-byte constant buffer via Map(WRITE_DISCARD) -> zero-stall GPU rename
        D3D11_MAPPED_SUBRESOURCE mapped = default;
        int hrMap = ((delegate* unmanaged[Stdcall]<void*, void*, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)Vtbl(_d3dContext)[14])(
            _d3dContext, _constantBuffer, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped);
        if (hrMap < 0) return hrMap;

        *(NeonShaderConstants*)mapped.pData = constants;

        // ID3D11DeviceContext::Unmap (slot 15)
        ((delegate* unmanaged[Stdcall]<void*, void*, uint, void>)Vtbl(_d3dContext)[15])(_d3dContext, _constantBuffer, 0);

        // 2) Bind RenderTarget, Viewport, Shaders, ConstantBuffer, and draw fullscreen triangle
        void* rtvPtr = rtv;
        // OMSetRenderTargets (slot 33)
        ((delegate* unmanaged[Stdcall]<void*, uint, void**, void*, void>)Vtbl(_d3dContext)[33])(_d3dContext, 1, &rtvPtr, null);

        // OMSetBlendState(null) (slot 35) -> overwrite RT directly (blending happens in 32-bit FP inside HLSL!)
        ((delegate* unmanaged[Stdcall]<void*, void*, float*, uint, void>)Vtbl(_d3dContext)[35])(_d3dContext, null, null, 0xFFFFFFFFu);

        var vp = new D3D11_VIEWPORT
        {
            TopLeftX = 0f,
            TopLeftY = 0f,
            Width = width,
            Height = height,
            MinDepth = 0f,
            MaxDepth = 1f
        };
        // RSSetViewports (slot 44)
        ((delegate* unmanaged[Stdcall]<void*, uint, D3D11_VIEWPORT*, void>)Vtbl(_d3dContext)[44])(_d3dContext, 1, &vp);

        // IASetInputLayout(null) (slot 17) & IASetPrimitiveTopology(TRIANGLELIST) (slot 24)
        ((delegate* unmanaged[Stdcall]<void*, void*, void>)Vtbl(_d3dContext)[17])(_d3dContext, null);
        ((delegate* unmanaged[Stdcall]<void*, uint, void>)Vtbl(_d3dContext)[24])(_d3dContext, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);

        // VSSetShader (slot 11) & PSSetShader (slot 9)
        ((delegate* unmanaged[Stdcall]<void*, void*, void**, uint, void>)Vtbl(_d3dContext)[11])(_d3dContext, _vertexShader, null, 0);
        ((delegate* unmanaged[Stdcall]<void*, void*, void**, uint, void>)Vtbl(_d3dContext)[9])(_d3dContext, _pixelShader, null, 0);

        // PSSetConstantBuffers (slot 16)
        void* cbPtr = _constantBuffer;
        ((delegate* unmanaged[Stdcall]<void*, uint, uint, void**, void>)Vtbl(_d3dContext)[16])(_d3dContext, 0, 1, &cbPtr);

        // Draw(3, 0) (slot 13) -> executes HLSL shader on every pixel of the strip on GPU
        ((delegate* unmanaged[Stdcall]<void*, uint, uint, void>)Vtbl(_d3dContext)[13])(_d3dContext, 3, 0);

        // Unbind RTV before Present to satisfy DXGI flip-model best practices
        void* nullRtv = null;
        ((delegate* unmanaged[Stdcall]<void*, uint, void**, void*, void>)Vtbl(_d3dContext)[33])(_d3dContext, 1, &nullRtv, null);

        // IDXGISwapChain::Present(0, 0) (slot 8)
        return ((delegate* unmanaged[Stdcall]<void*, uint, uint, int>)Vtbl(swapChain)[8])(swapChain, 0, 0);
    }

    public static bool IsDeviceLostHResult(int hr) =>
        hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET;

    public static void** Vtbl(void* comObj) => *(void***)comObj;

    private static int QueryInterface(void* comObj, Guid* iid, out void* ppv)
    {
        void* p = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)Vtbl(comObj)[0])(comObj, iid, &p);
        ppv = p;
        return hr;
    }

    public static void ComRelease(ref void* comObj)
    {
        if (comObj != null)
        {
            void* p = comObj;
            comObj = null;
            ((delegate* unmanaged[Stdcall]<void*, uint>)Vtbl(p)[2])(p);
        }
    }

    private static void* GetBlobPointer(void* blob) =>
        ((delegate* unmanaged[Stdcall]<void*, void*>)Vtbl(blob)[3])(blob);

    private static nuint GetBlobSize(void* blob) =>
        ((delegate* unmanaged[Stdcall]<void*, nuint>)Vtbl(blob)[4])(blob);

    private static string ReadBlobString(void* blob)
    {
        if (blob == null) return string.Empty;
        void* ptr = GetBlobPointer(blob);
        nuint len = GetBlobSize(blob);
        if (ptr == null || len == 0) return string.Empty;
        return Marshal.PtrToStringAnsi((IntPtr)ptr, (int)Math.Min(len, 1024)) ?? string.Empty;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ComRelease(ref _constantBuffer);
        ComRelease(ref _pixelShader);
        ComRelease(ref _vertexShader);
        ComRelease(ref _dcompDevice);
        ComRelease(ref _dxgiFactory2);
        ComRelease(ref _dxgiDevice);
        ComRelease(ref _d3dContext);
        ComRelease(ref _d3dDevice);
    }
}
