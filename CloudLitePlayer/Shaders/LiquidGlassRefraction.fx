// Pixel coordinates are relative to the clipped background, never the transport controls.
sampler2D scene : register(s0);
float2 ControlSize : register(c0);
float CornerRadius : register(c1);
float BevelWidth : register(c2);
float RefractionStrength : register(c3);
float ChromaticAberration : register(c4);
float RimHighlightStrength : register(c5);
float VibrancyBoost : register(c6);
float2 MouseUv : register(c7);
float HoverGlowStrength : register(c8);

float sdRoundedBox(float2 p, float2 halfSize, float r)
{
    float2 q = abs(p) - halfSize + r;
    return length(max(q, 0.0)) + min(0.0, max(q.x, q.y)) - r;
}

float4 softSample(float2 uv, float2 texel)
{
    // Rotated grid, inset half a texel to avoid transparent texture borders.
    float2 a = float2(0.42, 0.17) * texel;
    float2 b = float2(-0.17, 0.42) * texel;
    float2 lo = 0.5 * texel;
    float2 hi = 1.0 - lo;
    return 0.25 * (tex2D(scene, clamp(uv+a,lo,hi)) + tex2D(scene, clamp(uv-a,lo,hi))
                 + tex2D(scene, clamp(uv+b,lo,hi)) + tex2D(scene, clamp(uv-b,lo,hi)));
}

float4 main(float2 uv : TEXCOORD0) : COLOR0
{
    float2 size = max(ControlSize, 2.0);
    float2 texel = 1.0 / size;
    float2 h = 0.5 * size;
    float2 p = (uv - 0.5) * size;
    float r = min(CornerRadius, min(h.x,h.y));
    float d = sdRoundedBox(p,h,r);
    float2 dx = float2(0.5,0);
    float2 grad = float2(sdRoundedBox(p+dx,h,r)-sdRoundedBox(p-dx,h,r),
                         sdRoundedBox(p+dx.yx,h,r)-sdRoundedBox(p-dx.yx,h,r));
    float2 n = grad * rsqrt(max(dot(grad,grad), 0.00001));
    float t = saturate(1.0 + d / max(1.0, min(BevelWidth, min(h.x,h.y))));
    float slope = pow(t,1.65) * (1.0 - 0.18*t);
    float2 bend = n * (min(size.x,size.y) * slope) * texel;
    float2 green = uv - bend * RefractionStrength;
    float2 split = bend * ChromaticAberration;
    float4 g = softSample(green,texel);
    float4 red = softSample(green+split,texel);
    float4 blue = softSample(green-split,texel);
    // WPF surfaces are premultiplied. Match the displaced channels to the central coverage.
    float3 rgb = float3(red.r * g.a / max(red.a,0.0001), g.g, blue.b * g.a / max(blue.a,0.0001));
    float lum = dot(rgb,float3(0.299,0.587,0.114));
    rgb = clamp(lerp(lum.xxx,rgb,VibrancyBoost),0.0,g.a);
    float fresnel = t*t*t;
    float rimBand = 1.0 - smoothstep(0.0,2.15,abs(d));
    float diagonal = dot(n,float2(-0.707107,-0.707107));
    float key = saturate(diagonal);
    float fill = saturate(-diagonal);
    float spec = (0.18 + 0.82*key*key + 0.46*fill*fill) * (0.72*rimBand + 0.28*fresnel);
    [branch] if (HoverGlowStrength > 0.001)
    {
        float2 delta = (uv - MouseUv) * size / max(1.0, min(size.x,size.y));
        float glow = exp2(-1.18 * dot(delta,delta));
        spec += saturate(HoverGlowStrength)*glow*(0.23 + 0.52*fresnel + 0.53*rimBand);
    }
    // Keep the existing rounded clip as the single coverage mask.
    return float4(lerp(rgb,g.aaa,saturate(spec * RimHighlightStrength)),g.a);
}
