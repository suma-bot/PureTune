// Apple Liquid Glass Physical Edge Refraction + Chromatic Aberration Pixel Shader (ps_3_0)
// Mounted ONLY on dedicated background VisualBrush host (never on foreground UI/text containers).

sampler2D implicitInput : register(s0);

// Control actual pixel dimensions (width, height) for aspect-correct SDF rounded pill & bevel
float2 ControlSize : register(c0);
// Pill corner radius in pixels (e.g., 28.0)
float CornerRadius : register(c1);
// Edge refraction bevel width in pixels (default 14.0)
float BevelWidth : register(c2);
// Refraction bend strength (default 0.035)
float RefractionStrength : register(c3);
// Edge RGB chromatic dispersion strength (default 0.008)
float ChromaticAberration : register(c4);

float sdRoundedBox(float2 p, float2 b, float r)
{
    float2 q = abs(p) - b + r;
    return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
}

float4 sampleSoft(float2 coord, float2 blurStep)
{
    float2 c = clamp(coord, 0.002, 0.998);
    float4 s0 = tex2D(implicitInput, clamp(c + float2(-blurStep.x, -blurStep.y), 0.002, 0.998));
    float4 s1 = tex2D(implicitInput, clamp(c + float2( blurStep.x, -blurStep.y), 0.002, 0.998));
    float4 s2 = tex2D(implicitInput, clamp(c + float2(-blurStep.x,  blurStep.y), 0.002, 0.998));
    float4 s3 = tex2D(implicitInput, clamp(c + float2( blurStep.x,  blurStep.y), 0.002, 0.998));
    return (s0 + s1 + s2 + s3) * 0.25;
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 size = max(ControlSize, float2(1.0, 1.0));
    float2 halfSize = size * 0.5;
    float r = min(CornerRadius, min(halfSize.x, halfSize.y));
    float bevel = max(BevelWidth, 1.0);

    // Center-origin pixel coordinate
    float2 p = (uv - 0.5) * size;
    float dist = sdRoundedBox(p, halfSize, r);

    // Light 4-tap softening step (~1.2px) so refracted bevel patterns remain crisp & recognizable
    float2 blurStep = 1.2 / size;

    // Flat center region (dist <= -BevelWidth): zero distortion, clean output
    if (dist <= -bevel)
    {
        return sampleSoft(uv, blurStep);
    }

    // Bevel progress t in [0, 1] from inner bevel edge to outer pill edge, curved lens profile t^2
    float t = saturate(1.0 + dist / bevel);
    float curve = t * t;

    // SDF gradient -> outward unit normal pointing toward pill edge
    float eps = 0.75;
    float gx = sdRoundedBox(p + float2(eps, 0.0), halfSize, r) - sdRoundedBox(p - float2(eps, 0.0), halfSize, r);
    float gy = sdRoundedBox(p + float2(0.0, eps), halfSize, r) - sdRoundedBox(p - float2(0.0, eps), halfSize, r);
    float2 grad = float2(gx, gy);
    float gradLen = max(length(grad), 0.0001);
    float2 normal = grad / gradLen;

    // Isotropic pixel-space refraction shift converted cleanly back to UV space
    float refDim = min(size.x, size.y);
    float2 normalUv = normal * (refDim / size);
    float2 offset = normalUv * (curve * RefractionStrength * 2.6);
    float2 disp = normalUv * (curve * ChromaticAberration * 2.2);

    // 3-channel RGB chromatic dispersion sampling along the curved glass bevel
    float4 sampleR = sampleSoft(uv - offset - disp, blurStep);
    float4 sampleG = sampleSoft(uv - offset, blurStep);
    float4 sampleB = sampleSoft(uv - offset + disp, blurStep);

    return float4(sampleR.r, sampleG.g, sampleB.b, sampleG.a);
}
