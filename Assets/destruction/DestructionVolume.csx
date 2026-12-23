//
// The shape of a hole, and its lining.
//
// Every hole is a convex volume made of flat faces: a rough chunk for a blast (several of
// them, one after another), a cone or a tube for a bullet, a thin slab for a laser. Cutting
// it out of the map's faces leaves edges on the volume's surface: the hole's rim. The lining is whatever part of the
// volume's own surface is behind the map faces the rim is on. It's worked out from the rim alone, so wherever a face
// was cut there's lining right behind the cut, whatever's behind it in the map - a solid wall, or nothing at all.
// Where the volume comes out of a wall again there's a rim on that side too, and past it no lining: a hole through.
//

/// <summary>
/// How a volume's corners make up its faces: each face's corners, counter-clockwise from outside, and which face is
/// across each of its edges.
/// </summary>
public sealed class DestructionTopology
{
	public List<int[]> Faces = new();
	public List<int[]> Neighbours = new();

	/// <summary>
	/// From faces in either order, with corners placed so they can be told to face out.
	/// </summary>
	public static DestructionTopology From( List<int[]> faces, Vector3[] points )
	{
		var result = new DestructionTopology();
		var middle = Vector3.Zero;
		foreach ( var p in points ) middle += p;
		middle /= points.Length;

		var edges = new Dictionary<int, int>();
		for ( int j = 0; j < faces.Count; j++ )
		{
			var f = faces[j];
			var n = DestructionMath.Cross( points[f[1]] - points[f[0]], points[f[2]] - points[f[0]] );
			if ( DestructionMath.Dot( n, points[f[0]] - middle ) < 0f ) Array.Reverse( f );
			result.Faces.Add( f );
			for ( int k = 0; k < f.Length; k++ ) edges[f[k] * 1024 + f[(k + 1) % f.Length]] = j;
		}
		foreach ( var f in result.Faces )
		{
			var across = new int[f.Length];
			for ( int k = 0; k < f.Length; k++ ) across[k] = edges[f[(k + 1) % f.Length] * 1024 + f[k]];
			result.Neighbours.Add( across );
		}
		return result;
	}

	/// <summary>
	/// The smallest convex shape around some points, as triangles: every three points with all the others behind
	/// them. For a dozen points or so. Four of them (nearly) in one plane can leave it open: then they're moved a
	/// little, and it tries again.
	/// </summary>
	public static DestructionTopology Hull( Vector3[] points )
	{
		var middle = Vector3.Zero;
		foreach ( var p in points ) middle += p;
		middle /= points.Length;
		for ( int attempt = 0; attempt < 4; attempt++ )
		{
			// (Around its middle, because far from the map's there aren't many decimals left)
			var around = new Vector3[points.Length];
			for ( int i = 0; i < around.Length; i++ ) around[i] = points[i] - middle;
			var faces = HullFaces( around );
			if ( IsClosed( faces ) ) return From( faces, points );
			for ( int i = 0; i < points.Length; i++ ) points[i] += (points[i] - middle) * (0.004f * ((i * 7 + attempt) % 5));
		}
		return null;
	}

	/// <summary>
	/// Does every edge have a face on both sides?
	/// </summary>
	static bool IsClosed( List<int[]> faces )
	{
		var edges = new Dictionary<int, int>();
		foreach ( var f in faces )
		{
			for ( int k = 0; k < f.Length; k++ )
			{
				var a = f[k];
				var b = f[(k + 1) % f.Length];
				var key = Math.Min( a, b ) * 1024 + Math.Max( a, b );
				edges[key] = edges.ContainsKey( key ) ? edges[key] + 1 : 1;
			}
		}
		foreach ( var count in edges.Values )
			if ( count != 2 ) return false;
		return faces.Count >= 4;
	}

	static List<int[]> HullFaces( Vector3[] points )
	{
		var faces = new List<int[]>();
		for ( int a = 0; a < points.Length; a++ )
			for ( int b = a + 1; b < points.Length; b++ )
			{
				var edge = points[b] - points[a];
				for ( int c = b + 1; c < points.Length; c++ )
				{
					var n = DestructionMath.Cross( edge, points[c] - points[a] );
					var w = DestructionMath.Dot( n, points[a] );
					if ( w < 0f ) { n = -n; w = -w; }
					var outermost = true;
					for ( int i = 0; i < points.Length; i++ )
					{
						if ( DestructionMath.Dot( n, points[i] ) <= w || i == a || i == b || i == c ) continue;
						outermost = false;
						break;
					}
					if ( outermost ) faces.Add( new int[] { a, b, c } );
				}
			}
		return faces;
	}

	/// <summary>
	/// A bullet hole: a ring of corners in front of the surface, then either a ring behind it (a tube) or a ring
	/// part way down and the tip (a pit).
	/// </summary>
	public static DestructionTopology Hole( bool through, Vector3[] points, int sides )
	{
		var faces = new List<int[]>();
		var front = new int[sides];
		var back = new int[sides];
		for ( int i = 0; i < sides; i++ )
		{
			var next = (i + 1) % sides;
			front[i] = i;
			back[i] = sides + i;
			faces.Add( new int[] { i, next, sides + next, sides + i } );
			if ( !through ) faces.Add( new int[] { sides + i, sides + next, sides * 2 } );
		}
		faces.Add( front );
		if ( through ) faces.Add( back );
		return From( faces, points );
	}
}

/// <summary>
/// A hole's volume in the world.
/// </summary>
public sealed class DestructionVolume
{
	public Vector3[] Points;
	public DestructionTopology Topology;
	/// <summary>The plane of each face, facing out: inside is normal · x &lt;= distance.</summary>
	public Vector3[] Normals;
	public float[] Distances;
	public Vector3 Centre;
	/// <summary>Everything within Inner of the centre is in the volume, and nothing past Outer is.</summary>
	public float Inner;
	public float Outer;

	/// <summary>
	/// Spheres that hold all of it between them, and how big they are: one for most, a row of them for a long one.
	/// </summary>
	public Vector3[] Spheres;
	public float SphereRadius;
	/// <summary>Which of its faces are known to be out in the open, so there's never lining there. Null if none are.</summary>
	public bool[] Open;
	/// <summary>
	/// The face where it ends inside something, or -1. That's always lined: the faces next to it can be in an older cut,
	/// and say nothing about it.
	/// </summary>
	public int End = -1;

	int _separating;

	public static DestructionVolume Create( Vector3[] points, DestructionTopology topology )
	{
		var volume = new DestructionVolume { Points = points, Topology = topology };
		var centre = Vector3.Zero;
		foreach ( var p in points ) centre += p;
		centre /= points.Length;
		volume.Centre = centre;
		foreach ( var p in points ) volume.Outer = MathF.Max( volume.Outer, (p - centre).Length );

		var count = topology.Faces.Count;
		volume.Normals = new Vector3[count];
		volume.Distances = new float[count];
		volume.Inner = DestructionMath.Huge;
		for ( int j = 0; j < count; j++ )
		{
			var f = topology.Faces[j];
			var a = points[f[0]];
			var n = DestructionMath.Cross( points[f[1]] - a, points[f[2]] - a ).Normal;
			volume.Normals[j] = n;
			volume.Distances[j] = DestructionMath.Dot( n, a );
			volume.Inner = MathF.Min( volume.Inner, volume.Distances[j] - DestructionMath.Dot( n, centre ) );
		}
		volume.Spheres = new Vector3[] { centre };
		volume.SphereRadius = volume.Outer;
		return volume;
	}

	/// <summary>
	/// What a laser takes out as it sweeps from one place to another: a thin slab between the beam's start and end
	/// where it was (a) and where it is now (b). It starts out in the open, and may come out there again.
	/// </summary>
	public static DestructionVolume Slab( Vector3 a0, Vector3 a1, Vector3 b0, Vector3 b1, float width, bool comesOut )
	{
		var along = (a1 - a0 + b1 - b0).Normal;
		var n = DestructionMath.Cross( along, b0 - a0 + b1 - a1 ).Normal;
		var half = width * 0.5f;

		// It reaches a little over at both sides, so it joins up with the ones before and after
		var over = DestructionMath.Cross( n, along ).Normal * half;
		if ( DestructionMath.Dot( over, b0 - a0 + b1 - a1 ) < 0f ) over = -over;
		a0 -= over; a1 -= over; b0 += over; b1 += over;
		var points = new Vector3[]
		{
			a0 + n * half, a1 + n * half, b1 + n * half, b0 + n * half,
			a0 - n * half, a1 - n * half, b1 - n * half, b0 - n * half,
		};

		var faces = new List<int[]>();
		for ( int i = 0; i < 4; i++ ) faces.Add( new int[] { i, (i + 1) % 4, 4 + (i + 1) % 4, 4 + i } );

		// The beam can turn as it sweeps. Then the flat sides are two triangles each, folded outwards.
		var fold = DestructionMath.Dot( n, a0 + b1 - a1 - b0 );
		if ( MathF.Abs( fold ) < 0.01f )
		{
			faces.Add( new int[] { 0, 1, 2, 3 } );
			faces.Add( new int[] { 4, 5, 6, 7 } );
		}
		else
		{
			var front = fold > 0f ? 0 : 4;
			var back = 4 - front;
			faces.Add( new int[] { front, front + 1, front + 2 } );
			faces.Add( new int[] { front, front + 2, front + 3 } );
			faces.Add( new int[] { back, back + 1, back + 3 } );
			faces.Add( new int[] { back + 1, back + 2, back + 3 } );
		}

		var volume = Create( points, DestructionTopology.From( faces, points ) );
		volume.Open = new bool[faces.Count];
		volume.Open[1] = comesOut;
		volume.Open[3] = true;
		if ( !comesOut ) volume.End = 1;
		var wide = MathF.Max( (a0 - b0).Length, (a1 - b1).Length );
		var length = MathF.Max( (a0 - a1).Length, (b0 - b1).Length );
		var count = Math.Clamp( (int)MathF.Ceiling( length / MathF.Max( wide, 32f ) ), 1, 32 );
		volume.Spheres = new Vector3[count];
		for ( int i = 0; i < count; i++ )
		{
			var t = (i + 0.5f) / count;
			volume.Spheres[i] = (a0 + (a1 - a0) * t + b0 + (b1 - b0) * t) * 0.5f;
		}
		volume.SphereRadius = new Vector2( wide * 0.5f + half, length / count * 0.5f + half ).Length + 0.5f;
		return volume;
	}

	/// <summary>
	/// Can something this big around here reach into it? Quicker than looking at its corners.
	/// </summary>
	public bool Reaches( Vector3 middle, float radius )
	{
		for ( int i = Normals.Length - 1; i >= 0; i-- )
			if ( DestructionMath.Dot( Normals[i], middle ) - Distances[i] > radius ) return false;
		return true;
	}

	/// <summary>
	/// Where a polygon is: -1 outside, 1 inside, 0 across the surface. <paramref name="crossing"/> gets the faces
	/// whose planes can cut it, or stays empty if it's big and could be cut by any. Spheres settle most of it: testing every corner against every plane is slow in
	/// script.
	/// </summary>
	public int Classify( List<Vector3> corners, List<int> crossing )
	{
		crossing.Clear();
		var middle = Vector3.Zero;
		foreach ( var c in corners ) middle += c;
		middle /= corners.Count;
		var size = 0f;
		foreach ( var c in corners ) size = MathF.Max( size, (c - middle).Length );
		size += 0.02f;

		var away = (middle - Centre).Length;
		if ( away - size > Outer ) return -1;
		if ( away + size < Inner ) return 1;

		// Its plane misses the volume altogether
		var flat = DestructionMath.Cross( corners[1] - corners[0], corners[2] - corners[0] ).Normal;
		if ( flat.Length > 0.5f && corners.Count == 3 && MathF.Abs( DestructionMath.Dot( flat, Centre - corners[0] ) ) > Outer ) return -1;
		// A big one can't be inside, and is quicker to cut than to test
		if ( size > Outer ) return 0;

		var normals = Normals;
		var distances = Distances;

		// What had the last one outside often has the next one too
		var still = true;
		foreach ( var c in corners )
			if ( DestructionMath.Dot( normals[_separating], c ) - distances[_separating] <= 0.01f ) { still = false; break; }
		if ( still ) return -1;

		for ( int i = 0; i < normals.Length; i++ )
		{
			var m = DestructionMath.Dot( normals[i], middle ) - distances[i];
			if ( m < -size ) continue;
			if ( m > size ) { _separating = i; return -1; }

			var outside = true;
			var inside = true;
			foreach ( var c in corners )
			{
				var d = DestructionMath.Dot( normals[i], c ) - distances[i];
				if ( d <= 0.01f ) outside = false;
				if ( d > -0.01f ) inside = false;
			}
			if ( outside ) { _separating = i; return -1; }
			if ( !inside ) crossing.Add( i );
		}
		return crossing.Count == 0 ? 1 : 0;
	}

	/// <summary>
	/// Where a plane crosses the volume: a convex polygon, counter-clockwise in the plane's coordinates, and which
	/// of the volume's faces each of its edges is on. Found by walking around the volume from face to face. Left
	/// empty if it misses.
	/// </summary>
	public void Section( Vector3 origin, Vector3 u, Vector3 v, List<Vector2> poly, List<int> tags )
	{
		poly.Clear();
		tags.Clear();
		var n = DestructionMath.Cross( u, v );
		var w = DestructionMath.Dot( n, origin );
		if ( MathF.Abs( DestructionMath.Dot( n, Centre ) - w ) >= Outer ) return;

		var height = new float[Points.Length];
		for ( int i = 0; i < height.Length; i++ ) height[i] = DestructionMath.Dot( n, Points[i] ) - w;

		var faces = Topology.Faces;
		var face = -1;
		for ( int j = 0; j < faces.Count && face < 0; j++ )
		{
			var f = faces[j];
			var above = height[f[0]] >= 0f;
			for ( int k = 1; k < f.Length; k++ )
				if ( (height[f[k]] >= 0f) != above ) { face = j; break; }
		}
		if ( face < 0 ) return;

		// Leave each face by the edge going down through the plane, into the face across it
		var start = face;
		for ( int guard = 0; guard < faces.Count; guard++ )
		{
			var f = faces[face];
			var next = -1;
			for ( int k = 0; k < f.Length; k++ )
			{
				var a = f[k];
				var b = f[(k + 1) % f.Length];
				if ( height[a] < 0f || height[b] >= 0f ) continue;
				var p = Points[a] + (Points[b] - Points[a]) * (height[a] / (height[a] - height[b])) - origin;
				poly.Add( new Vector2( DestructionMath.Dot( p, u ), DestructionMath.Dot( p, v ) ) );
				next = Topology.Neighbours[face][k];
				break;
			}
			if ( next < 0 ) break;
			// The edge from here on is on the next face
			tags.Add( next );
			face = next;
			if ( face == start ) break;
		}

		if ( poly.Count < 3 || DestructionPolygon.Area2( poly.ToArray() ) >= 0f ) return;
		poly.Reverse();
		tags.Reverse();
		// Each edge now starts at its other end
		var first = tags[0];
		tags.RemoveAt( 0 );
		tags.Add( first );
	}
}

/// <summary>
/// Works out a hole's lining from its rim.
/// </summary>
public static class DestructionLining
{
	/// <summary>
	/// The lining, as convex polygons facing into the hole. The rim is given as the volume's face each piece of it
	/// is on, and in threes its two ends and the way the map face it was cut from faces.
	/// </summary>
	public static List<Vector3[]> Build( DestructionVolume volume, List<int> rimFace, List<Vector3> rim )
	{
		var output = new List<Vector3[]>();
		var faces = volume.Topology.Faces;
		var byFace = new List<int>[faces.Count];
		for ( int i = 0; i < rimFace.Count; i++ )
		{
			if ( byFace[rimFace[i]] is null ) byFace[rimFace[i]] = new List<int>();
			byFace[rimFace[i]].Add( i );
		}

		// A sliver of rim - a corner just under the surface, or another hole's edge just showing - tells what's in
		// that corner, but not what the rest of the face is like. Better that that goes by the faces around it.
		var sliver = new bool[faces.Count];
		var rest = new List<Vector3[]>[faces.Count];
		for ( int j = 0; j < faces.Count; j++ )
		{
			if ( byFace[j] is null ) continue;
			var length = 0f;
			foreach ( var i in byFace[j] ) length += (rim[i * 3] - rim[i * 3 + 1]).Length;
			var size = 0f;
			for ( int k = 1; k < faces[j].Length; k++ ) size = MathF.Max( size, (volume.Points[faces[j][k]] - (volume.Points[faces[j][0]])).Length );
			sliver[j] = length < size * 0.12f;
		}

		// Faces the rim doesn't cross are like whatever's next to them: how strongly their neighbours say they're
		// behind the map (above zero) or in front of it
		var votes = new float[faces.Count];
		var done = new bool[faces.Count];
		for ( int j = 0; j < faces.Count; j++ )
		{
			if ( volume.Open is not null && volume.Open[j] )
			{
				// What's next to it without rim in between is in the open too
				foreach ( var next in volume.Topology.Neighbours[j] ) votes[next] -= 1000f;
				done[j] = true;
				continue;
			}
			if ( byFace[j] is null || j == volume.End ) continue;

			var f = faces[j];
			var n = volume.Normals[j];
			var origin = volume.Points[f[0]];
			var u = (volume.Points[f[1]] - origin).Normal;
			var v = DestructionMath.Cross( n, u );

			// The rim on this face, in its plane, with which side is the front
			var a = new List<Vector2>();
			var b = new List<Vector2>();
			var front = new List<Vector2>();
			foreach ( var i in byFace[j] )
			{
				var facing = To2D( rim[i * 3 + 2], u, v );
				if ( facing.Length < 0.02f ) continue;
				var from = To2D( rim[i * 3] - origin, u, v );
				var to = To2D( rim[i * 3 + 1] - origin, u, v );
				facing = facing.Normal;

				// The surface is in a lot of pieces, so a straight bit of rim is too. Join them up again.
				for ( int s = a.Count - 1; s >= 0; s-- )
				{
					if ( Vector2.Dot( front[s], facing ) < 0.9999f ) continue;
					if ( (a[s] - to).Length < 0.03f ) to = b[s];
					else if ( (b[s] - from).Length < 0.03f ) from = a[s];
					else continue;
					a.RemoveAt( s );
					b.RemoveAt( s );
					front.RemoveAt( s );
				}
				a.Add( from );
				b.Add( to );
				front.Add( facing );
			}
			if ( a.Count == 0 ) { sliver[j] = true; continue; }
			done[j] = !sliver[j];

			// The rim as plain numbers - each piece's start, the way it runs and its front - for IsBehind, which is
			// asked about every cell and goes through all of it each time
			var count = a.Count;
			var seg = new float[count * 6];
			for ( int s = 0; s < count; s++ )
			{
				seg[s * 6] = a[s].x;
				seg[s * 6 + 1] = a[s].y;
				seg[s * 6 + 2] = b[s].x - a[s].x;
				seg[s * 6 + 3] = b[s].y - a[s].y;
				seg[s * 6 + 4] = front[s].x;
				seg[s * 6 + 5] = front[s].y;
			}
			if ( sliver[j] ) rest[j] = new List<Vector3[]>();

			var whole = new Vector2[f.Length];
			for ( int k = 0; k < whole.Length; k++ ) whole[k] = To2D( volume.Points[f[k]] - origin, u, v );

			// Split the face along the rim
			var cells = new List<Vector2[]>();
			cells.Add( whole );
			for ( int s = 0; s < a.Count; s++ )
			{
				for ( int c = cells.Count - 1; c >= 0; c-- )
				{
					if ( !Crosses( cells[c], a[s], b[s] ) ) continue;
					var left = DestructionPolygon.ClipHalfPlane( cells[c], a[s], b[s], false );
					var right = DestructionPolygon.ClipHalfPlane( cells[c], a[s], b[s], true );
					if ( left.Length < 3 || right.Length < 3 || DestructionPolygon.Area2( left ) < DestructionPolygon.MinArea || DestructionPolygon.Area2( right ) < DestructionPolygon.MinArea ) continue;
					cells[c] = left;
					cells.Add( right );
				}
			}

			var large = DestructionPolygon.Area2( whole ) * 0.25f;
			foreach ( var cell in cells )
			{
				var middle = Vector2.Zero;
				foreach ( var p in cell ) middle += p;
				var unsure = sliver[j] && DestructionPolygon.Area2( cell ) > large;
				if ( !unsure && !IsBehind( middle.x / cell.Length, middle.y / cell.Length, seg, count ) ) continue;

				var poly = new Vector3[cell.Length];
				for ( int k = 0; k < poly.Length; k++ ) poly[k] = origin + u * cell[cell.Length - 1 - k].x + v * cell[cell.Length - 1 - k].y;
				if ( unsure ) rest[j].Add( poly );
				else output.Add( poly );
			}
			if ( sliver[j] ) continue;

			// What it says about the faces next to it. Close to the rim that's easily wrong, so it counts for less.
			var across = volume.Topology.Neighbours[j];
			for ( int k = 0; k < f.Length; k++ )
			{
				if ( byFace[across[k]] is not null && !sliver[across[k]] ) continue;
				var mid = (whole[k] + whole[(k + 1) % f.Length]) * 0.5f;
				var sure = DestructionMath.Huge;
				for ( int s = 0; s < a.Count; s++ ) sure = MathF.Min( sure, DistanceTo( mid, a[s], b[s] ) );
				votes[across[k]] += IsBehind( mid.x, mid.y, seg, count ) ? sure : -sure;
			}
		}

		// Faces next to each other without rim between them are all the same
		var group = new List<int>();
		for ( int j = 0; j < faces.Count; j++ )
		{
			if ( done[j] ) continue;
			if ( j == volume.End )
			{
				done[j] = true;
				var end = new Vector3[faces[j].Length];
				for ( int k = 0; k < end.Length; k++ ) end[k] = volume.Points[faces[j][end.Length - 1 - k]];
				output.Add( end );
				continue;
			}
			group.Clear();
			group.Add( j );
			done[j] = true;
			var vote = 0f;
			for ( int q = 0; q < group.Count; q++ )
			{
				vote += votes[group[q]];
				foreach ( var next in volume.Topology.Neighbours[group[q]] )
				{
					if ( done[next] || next == volume.End ) continue;
					done[next] = true;
					group.Add( next );
				}
			}
			if ( vote <= 0f ) continue;

			foreach ( var g in group )
			{
				if ( rest[g] is not null )
				{
					foreach ( var cell in rest[g] )
						if ( IsBehindAny( cell, rim ) ) output.Add( cell );
					continue;
				}
				var f = faces[g];
				var poly = new Vector3[f.Length];
				for ( int k = 0; k < poly.Length; k++ ) poly[k] = volume.Points[f[f.Length - 1 - k]];
				if ( IsBehindAny( poly, rim ) ) output.Add( poly );
			}
		}
		return output;
	}

	/// <summary>
	/// Is this behind any of the surfaces the hole is cut in? If it's in front of them all, it's out in the open.
	/// </summary>
	static bool IsBehindAny( Vector3[] poly, List<Vector3> rim )
	{
		var middle = Vector3.Zero;
		foreach ( var p in poly ) middle += p;
		middle /= poly.Length;
		for ( int i = 0; i < rim.Count; i += 3 )
			if ( DestructionMath.Dot( middle - rim[i], rim[i + 2] ) < 0f ) return true;
		return false;
	}

	static float DistanceTo( Vector2 p, Vector2 a, Vector2 b )
	{
		var edge = b - a;
		var t = (Vector2.Dot( p - a, edge ) / MathF.Max( Vector2.Dot( edge, edge ), 0.000001f )).Clamp( 0f, 1f );
		return (p - a - edge * t).Length;
	}

	static Vector2 To2D( Vector3 p, Vector3 u, Vector3 v ) => new Vector2( DestructionMath.Dot( p, u ), DestructionMath.Dot( p, v ) );

	static float Cross( Vector2 a, Vector2 b ) => a.x * b.y - a.y * b.x;

	/// <summary>
	/// Does any of this piece of rim lie in the polygon?
	/// </summary>
	static bool Crosses( Vector2[] poly, Vector2 a, Vector2 b )
	{
		var d = b - a;
		var from = 0f;
		var to = 1f;
		for ( int i = 0; i < poly.Length; i++ )
		{
			var p = poly[i];
			var edge = poly[(i + 1) % poly.Length] - p;
			var at = Cross( edge, a - p );
			var along = Cross( edge, d );
			if ( MathF.Abs( along ) < 0.00001f )
			{
				if ( at < 0f ) return false;
				continue;
			}
			var t = -at / along;
			if ( along > 0f ) from = MathF.Max( from, t );
			else to = MathF.Min( to, t );
			if ( from >= to ) return false;
		}
		return (to - from) * d.Length > 0.02f;
	}

	/// <summary>
	/// Is this point behind the map's faces? Usually it's on the same side of the whole rim. If not, look around
	/// from it: behind something means seeing the back of it. (Not all of them have to be. Inside a wall standing on
	/// a floor, you see the front of the floor running on underneath it.)
	/// </summary>
	/// (The rim comes as numbers, six for each piece: where it starts, the way it runs to its end, and which way
	/// its front is.)
	static bool IsBehind( float px, float py, float[] seg, int count )
	{
		var anyFront = false;
		var anyBack = false;
		for ( int s = 0; s < count; s++ )
		{
			var k = s * 6;
			if ( (px - seg[k]) * seg[k + 4] + (py - seg[k + 1]) * seg[k + 5] > 0f ) anyFront = true;
			else anyBack = true;
		}
		if ( anyFront != anyBack ) return anyBack;

		var none = 3.0e38f;
		var fronts = 0;
		var backs = 0;
		for ( int i = 0; i < 12; i++ )
		{
			var lx = LookX[i];
			var ly = LookY[i];
			var nearest = none;
			var seesBack = false;
			for ( int s = 0; s < count; s++ )
			{
				var k = s * 6;
				var ex = seg[k + 2];
				var ey = seg[k + 3];
				var facing = lx * ey - ly * ex;
				if ( facing < 0.00001f && facing > -0.00001f ) continue;
				var tx = seg[k] - px;
				var ty = seg[k + 1] - py;
				var t = (tx * ey - ty * ex) / facing;
				if ( t < 0f || t >= nearest ) continue;
				var along = (tx * ly - ty * lx) / facing;
				if ( along < 0f || along > 1f ) continue;
				nearest = t;
				seesBack = lx * seg[k + 4] + ly * seg[k + 5] > 0f;
			}
			if ( nearest == none ) continue;
			if ( seesBack ) backs++;
			else fronts++;
		}
		if ( backs + fronts >= 4 ) return backs * 2 >= fronts;

		// Hardly any rim here to see, so go by the nearest of it. Where two pieces meet they're as near as each
		// other: then it's the one that's more side on.
		var best = none;
		var squarest = 0f;
		var behind = false;
		for ( int s = 0; s < count; s++ )
		{
			var k = s * 6;
			var ex = seg[k + 2];
			var ey = seg[k + 3];
			var tx = px - seg[k];
			var ty = py - seg[k + 1];
			var along = (tx * ex + ty * ey) / MathF.Max( ex * ex + ey * ey, 0.000001f );
			along = along < 0f ? 0f : along > 1f ? 1f : along;
			var dx = tx - ex * along;
			var dy = ty - ey * along;
			var distance = MathF.Sqrt( dx * dx + dy * dy );
			var side = tx * seg[k + 4] + ty * seg[k + 5];
			var square = side < 0f ? -side : side;
			if ( distance > best + 0.01f || (distance > best - 0.01f && square <= squarest) ) continue;
			best = distance;
			squarest = square;
			behind = side <= 0f;
		}
		return behind;
	}

	// The ways to look around from a point: twelve, evenly, a little off the axes so not along a straight rim
	static readonly float[] LookX = Looks( false );
	static readonly float[] LookY = Looks( true );

	static float[] Looks( bool sine )
	{
		var looks = new float[12];
		for ( int i = 0; i < 12; i++ )
		{
			var angle = 0.2f + 6.2831855f * i / 12f;
			looks[i] = sine ? MathF.Sin( angle ) : MathF.Cos( angle );
		}
		return looks;
	}
}
