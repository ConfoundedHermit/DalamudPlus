Texture2D source : register(t0);
SamplerState sourceSampler : register(s0);

float4 ps_main(float4 pos : SV_POSITION, float4 color : COLOR0, float2 uv : TEXCOORD0) : SV_Target
{
    float3 rgb = color.rgb * source.Sample(sourceSampler, uv).rgb;
    return float4(rgb, 1.0f);
}

// fxc /T ps_5_0 /E ps_main /Fo convert-opaque.ps.bytes convert-opaque.ps.hlsl
