Shader "FOVFix/ScopeScan"
{
    SubShader
    {
        Cull Off ZWrite Off ZTest Always Blend Off
        CGINCLUDE
        #pragma target 4.5
        #include "UnityCG.cginc"
        float4x4 NonJitteredProj;
        sampler2D _SAOWhite, _SAOBlack;
        ENDCG
        // One row per ray, 32 rows per trial. Tiles contain front-facing copies
        // of the native lens at different distances with a fixed projected size.
        Pass
        {
            CGPROGRAM
            #pragma vertex vertScan
            #pragma fragment scan
            float4 _SAOAxes;  // projected U.xy, V.xy in fractions of a tile
            float4 vertScan(uint id : SV_VertexID) : SV_POSITION
            {
                return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0, 1);
            }
            float scan(float4 pixel : SV_POSITION) : SV_Target
            {
                uint x = (uint)pixel.x, row = (uint)pixel.y;
                uint tile = row / 32;
                float a = (row % 32) * (6.28318530718 / 32);
                float2 d = float2(cos(a), sin(a));
                float2 radius = _SAOAxes.xy * d.x + _SAOAxes.zw * d.y;
                if (x == 122) return length(radius);
                // The CPU fits the lens boundary from the last four columns.
                if (x > 120) return 0;
                // Projection already includes the D3D render-texture flip.
                float2 local = radius * (x / 120.0);
                float2 uv = (float2(tile % 16, tile / 16) + 0.5 + local) / float2(16, 8);
                return max(0, tex2Dlod(_SAOWhite, float4(uv,0,0)).r - tex2Dlod(_SAOBlack, float4(uv,0,0)).r);
            }
            ENDCG
        }
        // Fallback for a hidden primary lens or suppressed PiP. There is no live eyepiece depth here.
        Pass
        {
            ZWrite On ZTest LEqual ColorMask R
            CGPROGRAM
            #pragma vertex rimVertex
            #pragma fragment rimMask
            float4x4 _SAOPlane;
            float _SAOCoverage;
            float4 rimVertex(float4 v : POSITION) : SV_POSITION
            {
                float3 p = mul(_SAOPlane, v).xyz;
                #if UNITY_UV_STARTS_AT_TOP
                    p.y = -p.y;
                #endif
                #if defined(UNITY_REVERSED_Z)
                    p.z = 1 - p.z;
                #endif
                return float4(p, 1);
            }
            float rimMask() : SV_Target { return _SAOCoverage; }
            ENDCG
        }
        // 64 rays x 256 samples packed in columns 124..127 of the regular scan.
        // A four-column target uses the same layout for a display-only view.
        Pass
        {
            CGPROGRAM
            #pragma vertex rimQuad
            #pragma fragment rimSamples
            sampler2D _SAORimMask, _SAOHiddenLens;
            float _SAOUseDepth;
            float4 _SAORimOrigin, _SAORimU, _SAORimV;
            float4 rimQuad(uint id : SV_VertexID) : SV_POSITION
            {
                return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0, 1);
            }
            float rimSamples(float4 pixel : SV_POSITION) : SV_Target
            {
                uint row = (uint)pixel.y;
                float angle = (row % 64) * (6.28318530718 / 64);
                uint n = (row / 64) * 4 + ((uint)pixel.x % 4);
                float2 p = float2(cos(angle), sin(angle)) * (n * (1.25 / 256));
                if (_SAOUseDepth < 0.5)
                {
                    float4 uvMask=float4(0.5+p*0.4,0,0);
                    float open=step(0.5,tex2Dlod(_SAORimMask,uvMask).r);
                    // Hidden primary only. Keep its unoccluded silhouette in the
                    // same sample as the housing test. No second readback.
                    if (_SAOUseDepth < -0.5 && open < 0.5)
                        return 2*step(0.5,tex2Dlod(_SAOHiddenLens,uvMask).r);
                    return open;
                }
                float3 world = _SAORimOrigin.xyz + p.x*_SAORimU.xyz + p.y*_SAORimV.xyz;
                float4 h = mul(NonJitteredProj,mul(UNITY_MATRIX_V,float4(world,1)));
                if (h.w <= 0 || any(abs(h.xy) >= h.w)) return -1;
                float2 uv = h.xy / h.w * float2(0.5,-0.5) + 0.5;
                return round(tex2Dlod(_SAORimMask,float4(uv,0,0)).r * 255);
            }
            ENDCG
        }
        // Test five small depth offsets while preserving the projected shape.
        // Write only to a temporary R8 target. The game's depth is read-only.
        Pass
        {
            ZTest LEqual ZWrite Off ColorMask R Blend Off
            CGPROGRAM
            #pragma vertex seenVertex
            #pragma fragment seenLevel
            float4 _SAOTestPull;
            float4 seenVertex(float4 v : POSITION) : SV_POSITION
            {
                float4 view = mul(UNITY_MATRIX_MV,v);
                view.xyz *= 1 - _SAOTestPull.x / max(length(view.xyz),1e-3);
                return mul(NonJitteredProj,view);
            }
            float seenLevel() : SV_Target { return _SAOTestPull.y / 255.0; }
            ENDCG
        }
    }
}
