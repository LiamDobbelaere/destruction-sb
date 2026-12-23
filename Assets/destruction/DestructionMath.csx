//
// Small helpers that keep the rest of this fast.
//
// The script system runs a method many times faster once it has compiled it, which it does by itself after the
// method has run a few times. But it can't compile a method that uses certain things, and then all of that method
// stays slow:
//  - some of the engine's vector calls: Vector3.Dot, Cross, Distance, Min and Max, a rotation times a vector
//  - a box's Contains, Overlaps, Grow or AddPoint, and a transform's PointToWorld or PointToLocal
//  - a ray trace
//  - a lambda
//  - a constant that belongs to another type, even float.MaxValue or MathF.Tau (a static readonly field is fine)
//  - string.Split, and a Vector4 made from a Vector3
//
// So the code that runs for every face of a hole uses what's here instead, and whatever can't be avoided sits in a
// small method of its own, where it only slows down itself.
//

public static class DestructionMath
{
	/// <summary>Bigger than anything that's measured.</summary>
	public static readonly float Huge = 3.0e38f;
	public static readonly float Tau = 6.2831855f;
	public static readonly float Pi = 3.1415927f;

	public static float Dot( Vector3 a, Vector3 b ) => a.x * b.x + a.y * b.y + a.z * b.z;
	public static Vector3 Cross( Vector3 a, Vector3 b ) => new Vector3( a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x );
	public static Vector3 Min( Vector3 a, Vector3 b ) => new Vector3( MathF.Min( a.x, b.x ), MathF.Min( a.y, b.y ), MathF.Min( a.z, b.z ) );
	public static Vector3 Max( Vector3 a, Vector3 b ) => new Vector3( MathF.Max( a.x, b.x ), MathF.Max( a.y, b.y ), MathF.Max( a.z, b.z ) );
	public static Vector4 V4( Vector3 p, float w ) => new Vector4( p.x, p.y, p.z, w );

	public static bool Contains( BBox box, Vector3 p )
	{
		var lo = box.Mins;
		var hi = box.Maxs;
		return p.x >= lo.x && p.y >= lo.y && p.z >= lo.z && p.x <= hi.x && p.y <= hi.y && p.z <= hi.z;
	}

	public static bool Overlaps( BBox a, BBox b )
	{
		var lo = a.Mins;
		var hi = a.Maxs;
		var otherLo = b.Mins;
		var otherHi = b.Maxs;
		return lo.x <= otherHi.x && hi.x >= otherLo.x && lo.y <= otherHi.y && hi.y >= otherLo.y && lo.z <= otherHi.z && hi.z >= otherLo.z;
	}

	public static BBox Grow( BBox box, float by ) => new BBox( box.Mins - new Vector3( by, by, by ), box.Maxs + new Vector3( by, by, by ) );

	/// <summary>
	/// Does this transform leave points where they are? A compiled map's pieces all have one that does, and then
	/// there's nothing to work out.
	/// </summary>
	public static bool IsIdentity( Transform tx ) => tx.Position == Vector3.Zero && tx.Scale == Vector3.One && tx.Rotation == Rotation.Identity;

	// These can't be compiled, so they're here and not in the middle of something that can be.
	public static Vector3 ToWorld( Transform tx, Vector3 p ) => tx.PointToWorld( p );
	public static Vector3 ToLocal( Transform tx, Vector3 p ) => tx.PointToLocal( p );
	public static string[] Split( string text, char by ) => text.Split( by );
}
