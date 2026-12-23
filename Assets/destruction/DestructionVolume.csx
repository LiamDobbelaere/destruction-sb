//
// The shape of a hole, and its lining.
//
// Every hole is a convex volume made of flat faces: a lumpy ball for a blast, a cone or a tube for a bullet. Cutting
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
			var n = Vector3.Cross( points[f[1]] - points[f[0]], points[f[2]] - points[f[0]] );
			if ( Vector3.Dot( n, points[f[0]] - middle ) < 0f ) Array.Reverse( f );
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
	/// The corners of a ball of radius 1, ring by ring between its poles.
	/// </summary>
	public static Vector3[] BallPoints( int segments, int rings )
	{
		var points = new List<Vector3>();
		points.Add( Vector3.Up );
		for ( int i = 1; i < rings; i++ )
		{
			var theta = MathF.PI * i / rings;
			for ( int j = 0; j < segments; j++ )
			{
				var phi = MathF.Tau * j / segments;
				points.Add( new Vector3( MathF.Sin( theta ) * MathF.Cos( phi ), MathF.Sin( theta ) * MathF.Sin( phi ), MathF.Cos( theta ) ) );
			}
		}
		points.Add( Vector3.Down );
		return points.ToArray();
	}

	public static DestructionTopology Ball( int segments, int rings )
	{
		var points = BallPoints( segments, rings );
		var last = points.Length - 1;
		var faces = new List<int[]>();
		for ( int j = 0; j < segments; j++ )
		{
			faces.Add( new int[] { 0, Ring( segments, 1, j ), Ring( segments, 1, j + 1 ) } );
			for ( int i = 1; i < rings - 1; i++ )
				faces.Add( new int[] { Ring( segments, i, j ), Ring( segments, i, j + 1 ), Ring( segments, i + 1, j + 1 ), Ring( segments, i + 1, j ) } );
			faces.Add( new int[] { last, Ring( segments, rings - 1, j ), Ring( segments, rings - 1, j + 1 ) } );
		}
		return From( faces, points );
	}

	static int Ring( int segments, int i, int j ) => 1 + (i - 1) * segments + (j % segments);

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

	// For a ball: how it's turned and stretched. Undoing that makes it round again, which settles whether something
	// near its surface is in it far better than the two spheres above.
	bool _round;
	Rotation _turn;
	Vector3 _stretch;
	float _thinnest;
	/// <summary>A round ball's flat faces are at least this far out, when its corners are at 1.</summary>
	const float Flattest = 0.92f;
	int _separating;

	public void SetRound( Rotation turn, Vector3 stretch )
	{
		_round = true;
		_turn = turn.Inverse;
		_stretch = stretch;
		_thinnest = MathF.Min( stretch.x, MathF.Min( stretch.y, stretch.z ) );
	}

	public static DestructionVolume Create( Vector3[] points, DestructionTopology topology )
	{
		var volume = new DestructionVolume { Points = points, Topology = topology };
		var centre = Vector3.Zero;
		foreach ( var p in points ) centre += p;
		centre /= points.Length;
		volume.Centre = centre;
		foreach ( var p in points ) volume.Outer = MathF.Max( volume.Outer, p.Distance( centre ) );

		var count = topology.Faces.Count;
		volume.Normals = new Vector3[count];
		volume.Distances = new float[count];
		volume.Inner = float.MaxValue;
		for ( int j = 0; j < count; j++ )
		{
			var f = topology.Faces[j];
			var a = points[f[0]];
			var n = Vector3.Cross( points[f[1]] - a, points[f[2]] - a ).Normal;
			volume.Normals[j] = n;
			volume.Distances[j] = Vector3.Dot( n, a );
			volume.Inner = MathF.Min( volume.Inner, volume.Distances[j] - Vector3.Dot( n, centre ) );
		}
		return volume;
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
		foreach ( var c in corners ) size = MathF.Max( size, c.Distance( middle ) );
		size += 0.02f;

		var away = middle.Distance( Centre );
		if ( away - size > Outer ) return -1;
		if ( away + size < Inner ) return 1;

		// Its plane misses the volume altogether
		var flat = Vector3.Cross( corners[1] - corners[0], corners[2] - corners[0] ).Normal;
		var reach = _round ? (_turn * flat * _stretch).Length : Outer;
		if ( flat.Length > 0.5f && corners.Count == 3 && MathF.Abs( Vector3.Dot( flat, Centre - corners[0] ) ) > reach ) return -1;
		// A big one can't be inside, and is quicker to cut than to test
		if ( size > Outer ) return 0;
		if ( _round )
		{
			var round = (_turn * (middle - Centre) / _stretch).Length;
			if ( round - size / _thinnest > 1f ) return -1;
			if ( round + size / _thinnest < Flattest ) return 1;
		}

		var normals = Normals;
		var distances = Distances;

		// What had the last one outside often has the next one too
		var still = true;
		foreach ( var c in corners )
			if ( Vector3.Dot( normals[_separating], c ) - distances[_separating] <= 0.01f ) { still = false; break; }
		if ( still ) return -1;

		for ( int i = 0; i < normals.Length; i++ )
		{
			var m = Vector3.Dot( normals[i], middle ) - distances[i];
			if ( m < -size ) continue;
			if ( m > size ) { _separating = i; return -1; }

			var outside = true;
			var inside = true;
			foreach ( var c in corners )
			{
				var d = Vector3.Dot( normals[i], c ) - distances[i];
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
		var n = Vector3.Cross( u, v );
		var w = Vector3.Dot( n, origin );
		if ( MathF.Abs( Vector3.Dot( n, Centre ) - w ) >= Outer ) return;

		var height = new float[Points.Length];
		for ( int i = 0; i < height.Length; i++ ) height[i] = Vector3.Dot( n, Points[i] ) - w;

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
				poly.Add( new Vector2( Vector3.Dot( p, u ), Vector3.Dot( p, v ) ) );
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

		// A sliver of rim - another hole's edge just showing - can't tell what the rest of a face is like. Better
		// that those go by the faces around them.
		for ( int j = 0; j < faces.Count; j++ )
		{
			if ( byFace[j] is null ) continue;
			var length = 0f;
			foreach ( var i in byFace[j] ) length += rim[i * 3].Distance( rim[i * 3 + 1] );
			var size = 0f;
			for ( int k = 1; k < faces[j].Length; k++ ) size = MathF.Max( size, volume.Points[faces[j][k]].Distance( volume.Points[faces[j][0]] ) );
			if ( length < size * 0.1f ) byFace[j] = null;
		}

		// Faces the rim doesn't cross are like whatever's next to them: how strongly their neighbours say they're
		// behind the map (above zero) or in front of it
		var votes = new float[faces.Count];
		var done = new bool[faces.Count];
		for ( int j = 0; j < faces.Count; j++ )
		{
			if ( byFace[j] is null ) continue;

			var f = faces[j];
			var n = volume.Normals[j];
			var origin = volume.Points[f[0]];
			var u = (volume.Points[f[1]] - origin).Normal;
			var v = Vector3.Cross( n, u );

			// The rim on this face, in its plane, with which side is the front
			var a = new List<Vector2>();
			var b = new List<Vector2>();
			var front = new List<Vector2>();
			foreach ( var i in byFace[j] )
			{
				var facing = To2D( rim[i * 3 + 2], u, v );
				if ( facing.Length < 0.02f ) continue;
				a.Add( To2D( rim[i * 3] - origin, u, v ) );
				b.Add( To2D( rim[i * 3 + 1] - origin, u, v ) );
				front.Add( facing.Normal );
			}
			if ( a.Count == 0 ) continue;
			done[j] = true;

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

			foreach ( var cell in cells )
			{
				var middle = Vector2.Zero;
				foreach ( var p in cell ) middle += p;
				if ( !IsBehind( middle / cell.Length, a, b, front ) ) continue;

				var poly = new Vector3[cell.Length];
				for ( int k = 0; k < poly.Length; k++ ) poly[k] = origin + u * cell[cell.Length - 1 - k].x + v * cell[cell.Length - 1 - k].y;
				output.Add( poly );
			}

			// What it says about the faces next to it. Close to the rim that's easily wrong, so it counts for less.
			var across = volume.Topology.Neighbours[j];
			for ( int k = 0; k < f.Length; k++ )
			{
				if ( byFace[across[k]] is not null ) continue;
				var mid = (whole[k] + whole[(k + 1) % f.Length]) * 0.5f;
				var sure = float.MaxValue;
				for ( int s = 0; s < a.Count; s++ ) sure = MathF.Min( sure, DistanceTo( mid, a[s], b[s] ) );
				votes[across[k]] += IsBehind( mid, a, b, front ) ? sure : -sure;
			}
		}

		// Faces next to each other without rim between them are all the same
		var group = new List<int>();
		for ( int j = 0; j < faces.Count; j++ )
		{
			if ( done[j] ) continue;
			group.Clear();
			group.Add( j );
			done[j] = true;
			var vote = 0f;
			for ( int q = 0; q < group.Count; q++ )
			{
				vote += votes[group[q]];
				foreach ( var next in volume.Topology.Neighbours[group[q]] )
				{
					if ( done[next] ) continue;
					done[next] = true;
					group.Add( next );
				}
			}
			if ( vote <= 0f ) continue;

			foreach ( var g in group )
			{
				var f = faces[g];
				var poly = new Vector3[f.Length];
				for ( int k = 0; k < poly.Length; k++ ) poly[k] = volume.Points[f[f.Length - 1 - k]];
				output.Add( poly );
			}
		}
		return output;
	}

	static float DistanceTo( Vector2 p, Vector2 a, Vector2 b )
	{
		var edge = b - a;
		var t = (Vector2.Dot( p - a, edge ) / MathF.Max( Vector2.Dot( edge, edge ), 0.000001f )).Clamp( 0f, 1f );
		return (p - a - edge * t).Length;
	}

	static Vector2 To2D( Vector3 p, Vector3 u, Vector3 v ) => new Vector2( Vector3.Dot( p, u ), Vector3.Dot( p, v ) );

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
	static bool IsBehind( Vector2 point, List<Vector2> a, List<Vector2> b, List<Vector2> front )
	{
		var anyFront = false;
		var anyBack = false;
		for ( int s = 0; s < a.Count; s++ )
		{
			if ( Vector2.Dot( point - a[s], front[s] ) > 0f ) anyFront = true;
			else anyBack = true;
		}
		if ( anyFront != anyBack ) return anyBack;

		var fronts = 0;
		var backs = 0;
		for ( int i = 0; i < 12; i++ )
		{
			var angle = 0.2f + MathF.Tau * i / 12f;
			var look = new Vector2( MathF.Cos( angle ), MathF.Sin( angle ) );
			var nearest = float.MaxValue;
			var seesBack = false;
			for ( int s = 0; s < a.Count; s++ )
			{
				var edge = b[s] - a[s];
				var facing = Cross( look, edge );
				if ( MathF.Abs( facing ) < 0.00001f ) continue;
				var to = a[s] - point;
				var t = Cross( to, edge ) / facing;
				if ( t < 0f || t >= nearest ) continue;
				var along = Cross( to, look ) / facing;
				if ( along < 0f || along > 1f ) continue;
				nearest = t;
				seesBack = Vector2.Dot( look, front[s] ) > 0f;
			}
			if ( nearest == float.MaxValue ) continue;
			if ( seesBack ) backs++;
			else fronts++;
		}
		if ( backs + fronts >= 4 ) return backs * 2 >= fronts;

		// Hardly any rim here to see, so go by the nearest of it. Where two pieces meet they're as near as each
		// other: then it's the one that's more side on.
		var best = float.MaxValue;
		var squarest = 0f;
		var behind = false;
		for ( int s = 0; s < a.Count; s++ )
		{
			var distance = DistanceTo( point, a[s], b[s] );
			var to = point - a[s];
			var square = MathF.Abs( Vector2.Dot( to, front[s] ) );
			if ( distance > best + 0.01f || (distance > best - 0.01f && square <= squarest) ) continue;
			best = distance;
			squarest = square;
			behind = Vector2.Dot( to, front[s] ) <= 0f;
		}
		return behind;
	}
}
