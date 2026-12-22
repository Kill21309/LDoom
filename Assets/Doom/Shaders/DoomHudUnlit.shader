// Unlit shader for the head-locked status bar and weapon in the VR build.
//
// The window build draws these as UI; in VR they are plain quads hung in front
// of the head, because the platform's UI layer does not show in scene mode and
// our own UI scripts do not run on the device. A quad has to draw over the
// level whatever stands between it and the eye, so the shader ignores depth and
// queues last, and it blends alpha so Doom's transparent patch pixels and the
// soft screen-flash frame come out right. _Color is the tint the script moves:
// a weapon number dims through its alpha, a damage flash is painted red.
//
// The weapon and its muzzle flash are the only quads that need to be cut off:
// Doom draws the gun inside the 3D view and lets the status bar hide its lower
// half, while a quad has no such edge. The script puts one world-space plane,
// _HudClipPlane, at the bar's top edge every frame and marks those materials
// with _HudClip = 1; their pixels below the plane are discarded. Every other
// quad of the HUD sets _HudClip = 0 and is left whole.
Shader "Doom/HudUnlit"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _Color ("Tint", Color) = (1,1,1,1)
        _HudClip ("Clip Below The Bar", Range(0,1)) = 0
    }

    SubShader
    {
        Tags { "RenderType" = "Transparent" "Queue" = "Overlay" "IgnoreProjector" = "True" }
        LOD 100
        Cull Off
        ZWrite Off
        ZTest Always
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 2.0
            #include "UnityCG.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv     : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv  : TEXCOORD0;
                float3 world : TEXCOORD1;
            };

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;
            float _HudClip;
            float4 _HudClipPlane;    // xyz = normal, w = -dot(normal, point)

            v2f vert (appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.world = mul(unity_ObjectToWorld, v.vertex).xyz;
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                float inside = dot(i.world, _HudClipPlane.xyz) + _HudClipPlane.w;
                clip(lerp(1.0, inside, _HudClip));
                return tex2D(_MainTex, i.uv) * _Color;
            }
            ENDCG
        }
    }
}
