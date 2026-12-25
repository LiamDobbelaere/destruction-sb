// A piece of a map from a game that keeps its light in lightmaps (Half-Life, Quake), once it's been made editable.
// An editable mesh can't carry the coordinates into the lightmap, but on a flat wall they follow from the place in the
// world, so each wall's material says how. What a hole is lined with gets the light of the wall right in front of it.
import sbox.surface.v1;

public struct PiecePaint
{
	public float4 Shade : TEXCOORD5;   // the mesh's vertex colour: white on the map itself, darker inside a hole
}

[Stream( Stream.VertexPaintTint )]
public struct BakedPiece : ISurface
{
	typealias Varyings = PiecePaint;

	[Sampler( Filter.Point, Address.Wrap )] SamplerState PointSampler;
	[Sampler( Filter.Trilinear, Address.Clamp )] SamplerState LightSampler;

	[Srgb, Opacity] Texture2D Color;
	Texture2D LightmapR;
	Texture2D LightmapG;
	Texture2D LightmapB;

	// Where a place is in the lightmap: its dot product with xyz, plus w
	float4 LightU;
	float4 LightV;
	// How much each of the four lights stored in the lightmap counts
	float4 LightStyles = float4( 1, 0, 0, 0 );
	// Half-Life mixes light and colour as they are on the screen, and Quake doesn't smooth its textures
	float HalfLife = 1;

	public void Vertex( inout WorldVertexInput v, inout Varyings values )
	{
		if ( values.Shade.w == 0 ) values.Shade = 1;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float4 smooth = i.Sample( Color, i.Uv );
		float4 sharp = i.Sample( Color, i.Uv, PointSampler );
		float4 texel = HalfLife > 0.5 ? smooth : sharp;
		clip( texel.a - 0.5 );

		float2 at = float2( dot( i.Position, LightU.xyz ) + LightU.w, dot( i.Position, LightV.xyz ) + LightV.w );
		float3 light = float3(
			dot( i.SampleLevel( LightmapR, at, 0, LightSampler ), LightStyles ),
			dot( i.SampleLevel( LightmapG, at, 0, LightSampler ), LightStyles ),
			dot( i.SampleLevel( LightmapB, at, 0, LightSampler ), LightStyles ) );

		// Baked light comes from everywhere, so inside a hole which way a face points makes a bit of difference
		float3 shade = i.Varyings.Shade.rgb;
		if ( shade.r < 0.999 ) shade *= 0.8 + 0.3 * dot( i.FaceNormal, float3( 0.36, 0.48, 0.8 ) );

		if ( HalfLife > 0.5 )
		{
			float3 color = pow( SrgbLinearToGamma( texel.rgb ), 0.8 );
			o.Albedo = SrgbGammaToLinear( color * shade );
			o.Emission = SrgbGammaToLinear( saturate( saturate( light ) * ( 4.0 / 3.0 ) * color ) * shade );
		}
		else
		{
			o.Albedo = texel.rgb * shade;
			o.Emission = o.Albedo * 2 * light;
		}
		o.Opacity = 1;
		o.Roughness = 1;
		// The lightmap has all of the indirect light already
		o.AmbientOcclusion = 0;
	}
}
