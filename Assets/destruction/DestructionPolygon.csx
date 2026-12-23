//
// 2D polygon maths for cutting holes (see WorldDestruction.CutMesh). Everything here works on convex polygons
// given counter-clockwise as Vector2 arrays, in a surface's own plane. It's plain arithmetic, so every machine
// gets exactly the same result.
//

public static class DestructionPolygon
{
	/// <summary>
	/// Twice the signed area: positive when counter-clockwise.
	/// </summary>
	public static float Area2( Vector2[] p )
	{
		var a = 0f;
		for ( int i = 0; i < p.Length; i++ )
		{
			var j = (i + 1) % p.Length;
			a += p[i].x * p[j].y - p[j].x * p[i].y;
		}
		return a;
	}

	public static bool IsConvex( Vector2[] p )
	{
		if ( p.Length < 3 ) return false;
		for ( int i = 0; i < p.Length; i++ )
		{
			var a = p[i];
			var b = p[(i + 1) % p.Length];
			var c = p[(i + 2) % p.Length];
			if ( Cross( b - a, c - b ) < -0.001f ) return false;
		}
		return true;
	}

	static float Cross( Vector2 a, Vector2 b ) => a.x * b.y - a.y * b.x;

	/// <summary>
	/// The part of a polygon on the left of the line from a to b (or the right, when keepRight).
	/// </summary>
	public static Vector2[] ClipHalfPlane( Vector2[] poly, Vector2 a, Vector2 b, bool keepRight )
	{
		var result = new List<Vector2>();
		var edge = b - a;
		for ( int i = 0; i < poly.Length; i++ )
		{
			var p = poly[i];
			var q = poly[(i + 1) % poly.Length];
			var sp = Cross( edge, p - a );
			var sq = Cross( edge, q - a );
			if ( keepRight ) { sp = -sp; sq = -sq; }

			var pIn = sp >= 0f;
			var qIn = sq >= 0f;
			if ( pIn ) result.Add( p );
			if ( pIn != qIn ) result.Add( p + (q - p) * (sp / (sp - sq)) );
		}
		return result.ToArray();
	}

	/// <summary>
	/// The part of a polygon where a x + b y &lt;= c, keeping a number for each edge (the one starting at that
	/// corner); the edge this makes gets <paramref name="tag"/>. When a and b are about zero - the line comes from a
	/// plane lying in the polygon's own plane - it's all of it or none, by whether c is clearly above zero there, so
	/// a face lying on a volume's surface is never cut by it.
	/// </summary>
	public static void ClipTagged( List<Vector2> poly, List<int> tags, float a, float b, float c, int tag )
	{
		var count = poly.Count;
		if ( a * a + b * b < 0.000001f )
		{
			var mid = Vector2.Zero;
			foreach ( var p in poly ) mid += p;
			mid /= count;
			if ( c - (a * mid.x + b * mid.y) <= 0.02f ) { poly.Clear(); tags.Clear(); }
			return;
		}

		var normal = new Vector2( a, b );
		var side = new float[count];
		var cut = false;
		for ( int i = 0; i < count; i++ )
		{
			side[i] = c - Vector2.Dot( normal, poly[i] );
			if ( side[i] < 0f ) cut = true;
		}
		if ( !cut ) return;

		var result = new List<Vector2>();
		var resultTags = new List<int>();
		for ( int i = 0; i < count; i++ )
		{
			var j = (i + 1) % count;
			var pIn = side[i] >= 0f;
			var qIn = side[j] >= 0f;
			if ( pIn ) { result.Add( poly[i] ); resultTags.Add( tags[i] ); }
			if ( pIn == qIn ) continue;
			result.Add( poly[i] + (poly[j] - poly[i]) * (side[i] / (side[i] - side[j])) );
			resultTags.Add( pIn ? tag : tags[i] );
		}
		poly.Clear();
		poly.AddRange( result );
		tags.Clear();
		tags.AddRange( resultTags );
	}

	/// <summary>
	/// A convex polygon minus a convex hole, as convex pieces: for each edge of the hole, what lies outside it
	/// and inside all the edges before it. Never has a hole in the middle, which faces can't.
	/// </summary>
	public static List<Vector2[]> Subtract( Vector2[] poly, Vector2[] hole )
	{
		var pieces = new List<Vector2[]>();
		var rest = poly;
		for ( int i = 0; i < hole.Length && rest.Length >= 3; i++ )
		{
			var a = hole[i];
			var b = hole[(i + 1) % hole.Length];

			var edge = b - a;
			if ( edge.Length < 0.001f ) continue;

			// Both sides of the edge's line in one go
			var count = rest.Length;
			var side = new float[count];
			var anyIn = false;
			var anyOut = false;
			for ( int k = 0; k < count; k++ )
			{
				side[k] = Cross( edge, rest[k] - a );
				if ( side[k] >= 0f ) anyIn = true;
				else anyOut = true;
			}
			if ( !anyOut ) continue;
			if ( !anyIn )
			{
				pieces.Add( rest );
				break;
			}

			var inside = new List<Vector2>();
			var outside = new List<Vector2>();
			for ( int k = 0; k < count; k++ )
			{
				var next = (k + 1) % count;
				if ( side[k] >= 0f ) inside.Add( rest[k] );
				if ( side[k] <= 0f ) outside.Add( rest[k] );
				if ( side[k] * side[next] >= 0f ) continue;
				var p = rest[k] + (rest[next] - rest[k]) * (side[k] / (side[k] - side[next]));
				inside.Add( p );
				outside.Add( p );
			}
			if ( outside.Count >= 3 )
			{
				var piece = outside.ToArray();
				if ( Area2( piece ) > MinArea ) pieces.Add( piece );
			}
			rest = inside.ToArray();
		}
		return pieces;
	}

	/// <summary>
	/// The polygon without corners that lie on a side (clipping leaves them where a cut passes through a
	/// corner). Fewer than three left means it has no area.
	/// </summary>
	public static Vector2[] WithoutStraightCorners( Vector2[] poly )
	{
		var result = new List<Vector2>( poly );
		for ( int i = 0; i < result.Count && result.Count >= 3; )
		{
			var a = result[(i + result.Count - 1) % result.Count];
			var b = result[i];
			var c = result[(i + 1) % result.Count];
			if ( MathF.Abs( Cross( b - a, c - a ) ) < 0.0005f ) result.RemoveAt( i );
			else i++;
		}
		return result.ToArray();
	}

	/// <summary>
	/// Smaller pieces than this are dropped as slivers.
	/// </summary>
	public static readonly float MinArea = 0.002f;

	/// <summary>
	/// The part of a polygon inside an axis-aligned box.
	/// </summary>
	public static Vector2[] ClipToBox( Vector2[] poly, Vector2 min, Vector2 max )
	{
		var p = ClipHalfPlane( poly, new Vector2( min.x, min.y ), new Vector2( max.x, min.y ), false );
		if ( p.Length >= 3 ) p = ClipHalfPlane( p, new Vector2( max.x, min.y ), new Vector2( max.x, max.y ), false );
		if ( p.Length >= 3 ) p = ClipHalfPlane( p, new Vector2( max.x, max.y ), new Vector2( min.x, max.y ), false );
		if ( p.Length >= 3 ) p = ClipHalfPlane( p, new Vector2( min.x, max.y ), new Vector2( min.x, min.y ), false );
		return p;
	}

	public static Vector2[] Box( Vector2 min, Vector2 max ) => new Vector2[] { new Vector2( min.x, min.y ), new Vector2( max.x, min.y ), new Vector2( max.x, max.y ), new Vector2( min.x, max.y ) };

	/// <summary>
	/// Do two convex polygons overlap? Separating axis test over both polygons' edges.
	/// </summary>
	public static bool Overlaps( Vector2[] a, Vector2[] b )
	{
		return !HasSeparatingEdge( a, b ) && !HasSeparatingEdge( b, a );
	}

	static bool HasSeparatingEdge( Vector2[] a, Vector2[] b )
	{
		for ( int i = 0; i < a.Length; i++ )
		{
			var p = a[i];
			var edge = a[(i + 1) % a.Length] - p;
			// Clipping exactly through a corner leaves it twice. An edge with no length separates nothing.
			if ( edge.Length < 0.001f ) continue;
			var allRight = true;
			foreach ( var q in b )
			{
				if ( Cross( edge, q - p ) > 0.001f ) { allRight = false; break; }
			}
			if ( allRight ) return true;
		}
		return false;
	}

	/// <summary>
	/// Is the point inside the convex polygon, by more than margin?
	/// </summary>
	public static bool Contains( Vector2[] poly, Vector2 point, float margin )
	{
		for ( int i = 0; i < poly.Length; i++ )
		{
			var a = poly[i];
			var edge = poly[(i + 1) % poly.Length] - a;
			if ( Cross( edge, point - a ) / edge.Length < margin ) return false;
		}
		return true;
	}

	public static Vector2 Min( Vector2[] p )
	{
		var m = p[0];
		foreach ( var q in p ) m = new Vector2( MathF.Min( m.x, q.x ), MathF.Min( m.y, q.y ) );
		return m;
	}

	public static Vector2 Max( Vector2[] p )
	{
		var m = p[0];
		foreach ( var q in p ) m = new Vector2( MathF.Max( m.x, q.x ), MathF.Max( m.y, q.y ) );
		return m;
	}
}
