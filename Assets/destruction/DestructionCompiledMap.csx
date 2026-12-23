//
// Compiled maps. A map that's been compiled has no editable meshes (MeshComponent) left: its walls and floors
// are merged into a few big render models (AggregateRenderer) and their collision into one big triangle mesh
// (PhysicsCollider). WorldDestruction can only cut editable meshes, so this turns pieces of the map back into
// them, just before something cuts them.
//
// Each render model is still divided into fragments, one for each mesh and material the map was made of, and a
// fragment's triangles are one draw call of the model. A piece is one fragment made into a MeshComponent:
// its original is hidden, and its triangles are taken out of the map's collision.
//
// Maps from older games (mounted, like Garry's Mod's gm_construct) have most of their collision as solid convex
// blocks instead, one for each brush. Those can't be cut, so a block near a hole is taken out whole, after every
// piece with a face on it has been made: together they're its surface.
//
// Props are in the render models too, but their collision isn't in the world's mesh. That's what tells them apart,
// and they're left alone.
//
// Making a piece takes a while in script, so it's done ahead: pieces for the map around the players are built a
// little every frame, without showing them. A hole then only has to swap the ones it reaches for their originals,
// all in one go.
//
// Every machine makes its own pieces, from the same map, so they match. They aren't networked. They're known by
// name - the model and fragment they came from - because objects made on each machine have different ids.
//

public sealed class DestructionCompiledMap
{
	/// <summary>
	/// Tags of parts of a map's collision that aren't something to make a hole in.
	/// </summary>
	public static readonly string[] NotSolid = { "clipping", "source1_sky", "water", Fallen };

	/// <summary>
	/// Tag on a piece that has fallen out of the map. The engine calls anything with a mesh part of the world, but these
	/// aren't any more: they lie somewhere else on every machine.
	/// </summary>
	public static readonly string Fallen = "destruction_fallen";

	public static readonly string PieceName = "destruction piece ";

	readonly Scene _scene;
	readonly DestructionFaceIndex _index;
	bool _listed;
	bool _read;

	// The map's fragments, as parallel lists
	readonly List<AggregateRenderer> _renderers = new();
	readonly List<int> _fragments = new();
	readonly List<BBox> _bounds = new();
	readonly List<string> _names = new();
	readonly List<GameObject> _pieces = new();
	readonly List<PolygonMesh> _meshes = new();
	readonly List<List<int>> _found = new();
	readonly List<int> _state = new();
	const int New = 0;
	/// <summary>A piece of its own, in place of the original.</summary>
	const int Shown = 1;
	/// <summary>Not part of the world's collision: a prop.</summary>
	const int NotWorld = 2;
	/// <summary>Its mesh is built, but the original is still there.</summary>
	const int Built = 3;

	// The world's collision: its shape and triangles, and where each triangle is by a key made of its corners
	readonly List<PhysicsShape> _shapes = new();
	readonly List<List<Vector3>> _corners = new();
	readonly List<List<int>> _indices = new();
	readonly List<List<int>> _original = new();
	readonly List<uint[]> _unread = new();
	readonly Dictionary<Vector3, long> _triangles = new();
	readonly HashSet<int> _changedShapes = new();

	// The world's solid blocks, if it has any: the shape (null once it's been taken out), its bounds, its
	// corners three to a triangle, and once first needed the planes around it and the fragments on it
	readonly List<PhysicsShape> _blocks = new();
	readonly List<bool> _blockGone = new();
	readonly List<BBox> _blockBounds = new();
	readonly List<Vector3[]> _blockTriangles = new();
	readonly List<Vector4[]> _blockPlanes = new();
	readonly List<List<int>> _blockFragments = new();
	const string BlockName = "block ";

	// Fragments and blocks by the grid cells they're in. Ones covering a lot of cells are in a list of their own.
	const float GridCell = 512f;
	readonly Dictionary<long, List<int>> _fragmentCells = new();
	readonly List<int> _wideFragments = new();
	readonly Dictionary<long, List<int>> _blockCells = new();
	readonly List<int> _wideBlocks = new();

	// The middle of each triangle of a fragment, worked out when first needed
	readonly List<Vector3[]> _middles = new();

	public DestructionCompiledMap( Scene scene, DestructionFaceIndex index )
	{
		_scene = scene;
		_index = index;
	}

	/// <summary>
	/// How many fragments the map has. None when it isn't compiled.
	/// </summary>
	public int Count
	{
		get
		{
			List();
			return _fragments.Count;
		}
	}

	/// <summary>
	/// Has the map this was made from been taken away, for another one?
	/// </summary>
	public bool IsGone => _listed && !_renderers[0].IsValid();

	/// <summary>
	/// Take away the pieces of a map that's gone. They're not part of it, so they'd stay behind.
	/// </summary>
	public void Remove()
	{
		foreach ( var piece in _pieces )
			if ( piece.IsValid() ) piece.Destroy();
	}

	/// <summary>
	/// Is this one of the map's own collision objects, not a piece?
	/// </summary>
	public bool IsWhole( GameObject go )
	{
		if ( !go.IsValid() || Count == 0 ) return false;
		return _collision.Contains( go );
	}

	readonly HashSet<GameObject> _collision = new();
	readonly Dictionary<PhysicsShape, int> _blockOf = new();

	/// <summary>
	/// How far a ray that starts inside one of the map's solid blocks goes before it's out of it, or -1 if that
	/// isn't one of them.
	/// </summary>
	public float ThroughBlock( PhysicsShape shape, Vector3 from, Vector3 way )
	{
		int b;
		if ( shape is null || !_blockOf.TryGetValue( shape, out b ) ) return -1f;
		var nearest = DestructionMath.Huge;
		foreach ( var p in Planes( b ) )
		{
			var along = p.x * way.x + p.y * way.y + p.z * way.z;
			if ( along <= 0.0001f ) continue;
			var d = (p.w - (p.x * from.x + p.y * from.y + p.z * from.z)) / along;
			if ( d < nearest ) nearest = d;
		}
		return nearest < DestructionMath.Huge ? MathF.Max( nearest, 0f ) : -1f;
	}

	/// <summary>
	/// The map's collision objects, which impact effects get parented to.
	/// </summary>
	public List<GameObject> CollisionObjects()
	{
		var result = new List<GameObject>();
		foreach ( var c in _scene.GetAllComponents<PhysicsCollider>() )
			if ( c.Tags.Has( "world" ) && !c.Tags.HasAny( NotSolid ) && !c.Tags.Has( "source1_entity" ) ) result.Add( c.GameObject );
		return result;
	}

	/// <summary>
	/// List the map's fragments, once the map has loaded.
	/// </summary>
	void List()
	{
		if ( _listed ) return;
		foreach ( var map in _scene.GetAllComponents<MapInstance>() )
			if ( !map.IsLoaded ) return;

		// May have been here before the map finished loading
		_shapes.Clear(); _corners.Clear(); _indices.Clear(); _original.Clear(); _unread.Clear();
		_blocks.Clear(); _blockGone.Clear(); _blockBounds.Clear(); _blockTriangles.Clear(); _blockPlanes.Clear(); _blockFragments.Clear();
		_blockCells.Clear(); _wideBlocks.Clear(); _nearBlocks = null;
		_collision.Clear(); _blockOf.Clear();

		foreach ( var go in CollisionObjects() )
		{
			_collision.Add( go );
			var body = go.GetComponent<PhysicsCollider>().KeyframeBody;
			if ( body is null ) continue;
			foreach ( var shape in body.Shapes )
			{
				if ( !shape.IsMeshShape && !shape.IsHullShape ) continue;
				Vector3[] corners;
				uint[] indices;
				shape.Triangulate( out corners, out indices );

				if ( shape.IsHullShape )
				{
					var triangles = new Vector3[indices.Length];
					for ( int k = 0; k < triangles.Length; k++ ) triangles[k] = corners[(int)indices[k]];
					var bounds = BBox.FromPoints( corners );
					File( _blockCells, _wideBlocks, _blocks.Count, bounds );
					_blockOf[shape] = _blocks.Count;
					_blocks.Add( shape );
					_blockGone.Add( false );
					_blockBounds.Add( bounds );
					_blockTriangles.Add( triangles );
					_blockPlanes.Add( null );
					_blockFragments.Add( null );
					continue;
				}

				_shapes.Add( shape );
				_corners.Add( new List<Vector3>( corners ) );
				_unread.Add( indices );
				_indices.Add( new List<int>() );
				_original.Add( null );
			}
		}
		if ( _shapes.Count == 0 && _blocks.Count == 0 ) return;

		foreach ( var renderer in _scene.GetAllComponents<AggregateRenderer>() )
		{
			var model = renderer.Model;
			if ( model is null ) continue;
			// Scripts can't use the fragments' own type, so they're read from the renderer's saved form
			var fragments = renderer.Serialize()["Fragments"].AsArray();
			for ( int i = 0; i < fragments.Count; i++ )
			{
				var saved = fragments[i]["Bounds"];
				var bounds = new BBox( Vector3.Parse( saved["Mins"].ToString() ), Vector3.Parse( saved["Maxs"].ToString() ) );
				File( _fragmentCells, _wideFragments, _fragments.Count, bounds );
				_renderers.Add( renderer );
				_fragments.Add( i );
				_bounds.Add( bounds );
				_names.Add( $"{PieceName}{model.Name} {i}" );
				_pieces.Add( null );
				_meshes.Add( null );
				_found.Add( null );
				_state.Add( New );
				_middles.Add( null );
			}
		}
		_listed = _fragments.Count > 0;
	}

	int _readShape;
	int _readTriangle;

	/// <summary>
	/// Go through the triangles of the world's collision, so a fragment's can be found in it. True once that's
	/// done. There can be a lot, so it stops when the time's up and carries on next time.
	/// </summary>
	bool Read( RealTimeSince timer, float budgetMs )
	{
		List();
		if ( !_listed ) return false;
		while ( !_read )
		{
			if ( _readShape >= _shapes.Count )
			{
				_read = true;
				_unread.Clear();
				break;
			}

			var corners = _corners[_readShape];
			var unread = _unread[_readShape];
			var list = _indices[_readShape];
			var shape = _readShape * 100000000L;
			for ( int k = _readTriangle; k + 2 < unread.Length; k += 3 )
			{
				if ( k % 192 == 0 && k != _readTriangle && timer * 1000f > budgetMs )
				{
					_readTriangle = k;
					return false;
				}
				var a = (int)unread[k];
				var b = (int)unread[k + 1];
				var c = (int)unread[k + 2];
				list.Add( a );
				list.Add( b );
				list.Add( c );
				_triangles[TriangleKey( corners[a], corners[b], corners[c] )] = shape + k;
			}
			_original[_readShape] = new List<int>( list );
			_readShape++;
			_readTriangle = 0;
		}
		return true;
	}

	static void File( Dictionary<long, List<int>> cells, List<int> wide, int item, BBox box )
	{
		var x0 = Cell( box.Mins.x ); var y0 = Cell( box.Mins.y ); var z0 = Cell( box.Mins.z );
		var x1 = Cell( box.Maxs.x ); var y1 = Cell( box.Maxs.y ); var z1 = Cell( box.Maxs.z );
		if ( (x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1) > 64 )
		{
			wide.Add( item );
			return;
		}
		for ( int x = x0; x <= x1; x++ )
			for ( int y = y0; y <= y1; y++ )
				for ( int z = z0; z <= z1; z++ )
				{
					var key = DestructionFaceIndex.CellKey( x, y, z );
					if ( !cells.ContainsKey( key ) ) cells[key] = new List<int>();
					cells[key].Add( item );
				}
	}

	static int Cell( float at ) => (int)MathF.Floor( at / GridCell );

	/// <summary>
	/// The fragments or blocks whose bounds overlap this box, in order.
	/// </summary>
	static List<int> Overlapping( Dictionary<long, List<int>> cells, List<int> wide, List<BBox> bounds, BBox box )
	{
		var result = new List<int>();
		foreach ( var i in wide )
			if ( DestructionMath.Overlaps( bounds[i], box ) ) result.Add( i );

		var x1 = Cell( box.Maxs.x ); var y1 = Cell( box.Maxs.y ); var z1 = Cell( box.Maxs.z );
		for ( int x = Cell( box.Mins.x ); x <= x1; x++ )
			for ( int y = Cell( box.Mins.y ); y <= y1; y++ )
				for ( int z = Cell( box.Mins.z ); z <= z1; z++ )
				{
					var key = DestructionFaceIndex.CellKey( x, y, z );
					if ( !cells.ContainsKey( key ) ) continue;
					foreach ( var i in cells[key] )
						if ( DestructionMath.Overlaps( bounds[i], box ) && !result.Contains( i ) ) result.Add( i );
				}
		result.Sort();
		return result;
	}

	static BBox Around( Vector3 centre, float reach ) => new BBox( centre - new Vector3( reach, reach, reach ), centre + new Vector3( reach, reach, reach ) );

	/// <summary>
	/// Swap every piece of the map that reaches into this sphere for an editable one. Usually they've been built
	/// already. If not and the time's up before they are, false: nothing has changed yet, call it again next frame.
	/// </summary>
	public bool Prepare( Vector3 centre, float reach, float budgetMs )
	{
		if ( Count == 0 ) return true;
		RealTimeSince timer = 0;
		if ( !Read( timer, budgetMs ) ) return false;

		var box = Around( centre, reach );
		var blocks = new List<int>();
		var wanted = Overlapping( _fragmentCells, _wideFragments, _bounds, box );
		foreach ( var b in Overlapping( _blockCells, _wideBlocks, _blockBounds, box ) )
		{
			if ( _blockGone[b] ) continue;
			blocks.Add( b );
			foreach ( var i in OnBlock( b ) ) wanted.Add( i );
		}

		foreach ( var i in wanted )
			if ( !Build( i, timer, budgetMs ) ) return false;
		Swap( wanted, blocks );
		return true;
	}

	/// <summary>
	/// What of the map reaches into this sphere but isn't an editable piece yet: meshes, in world space, and their
	/// names. False if the time's up before they're all built: call it again next frame.
	/// </summary>
	public bool Whole( Vector3 centre, float reach, float budgetMs, List<PolygonMesh> meshes, List<string> names )
	{
		meshes.Clear();
		names.Clear();
		if ( Count == 0 ) return true;
		RealTimeSince timer = 0;
		if ( !Read( timer, budgetMs ) ) return false;
		var near = Overlapping( _fragmentCells, _wideFragments, _bounds, Around( centre, reach ) );
		foreach ( var i in near )
			if ( !Build( i, timer, budgetMs ) ) return false;
		foreach ( var i in near )
		{
			if ( _state[i] != Built ) continue;
			meshes.Add( _meshes[i] );
			names.Add( _names[i] );
		}
		return true;
	}

	/// <summary>
	/// Build a bit more of the map around these points, for as long as the budget allows. Nearest first, a ring of
	/// grid cells at a time.
	/// </summary>
	public void Work( List<Vector3> around, float budgetMs )
	{
		if ( Count == 0 || around.Count == 0 ) return;
		RealTimeSince timer = 0;
		if ( !Read( timer, budgetMs ) ) return;

		// Players moved to another cell: start again from there
		var where = 0L;
		foreach ( var p in around ) where += DestructionFaceIndex.CellKey( Cell( p.x ), Cell( p.y ), Cell( p.z ) );
		if ( where != _workWhere )
		{
			_workWhere = where;
			_workRing = 0;
			_work.Clear();
		}

		while ( timer * 1000f < budgetMs )
		{
			if ( _work.Count == 0 )
			{
				if ( _workRing > WorkRings ) return;
				foreach ( var p in around )
				{
					var box = Around( p, _workRing * GridCell * 0.5f + 64f );
					foreach ( var i in Overlapping( _fragmentCells, _wideFragments, _bounds, box ) )
						if ( _state[i] == New ) _work.Add( i );
					foreach ( var b in Overlapping( _blockCells, _wideBlocks, _blockBounds, box ) )
						if ( _blockFragments[b] is null ) _work.Add( -1 - b );
				}
				_workRing++;
				continue;
			}

			var next = _work[_work.Count - 1];
			if ( next < 0 )
			{
				foreach ( var i in OnBlock( -1 - next ) )
					if ( _state[i] == New ) _work.Insert( 0, i );
				_work.Remove( next );
				continue;
			}
			if ( !Build( next, timer, budgetMs ) ) return;
			_work.RemoveAt( _work.Count - 1 );
		}
	}

	/// <summary>
	/// How far ahead to build, in half grid cells.
	/// </summary>
	const int WorkRings = 12;
	readonly List<int> _work = new();
	long _workWhere;
	int _workRing;

	/// <summary>
	/// Is everything around the players built?
	/// </summary>
	public bool IsWorkDone => _workRing > WorkRings && _work.Count == 0;

	void RemoveBlock( int b )
	{
		if ( _blockGone[b] ) return;
		_blockGone[b] = true;
		if ( _blocks[b].IsValid() ) _blocks[b].Remove();
		_blocks[b] = null;
	}

	/// <summary>
	/// The fragments with a triangle on this block.
	/// </summary>
	List<int> OnBlock( int b )
	{
		if ( _blockFragments[b] is not null ) return _blockFragments[b];

		var box = DestructionMath.Grow( _blockBounds[b], 1f );
		var result = new List<int>();
		foreach ( var i in Overlapping( _fragmentCells, _wideFragments, _bounds, box ) )
		{
			foreach ( var middle in Middles( i ) )
			{
				if ( !DestructionMath.Contains( box, middle ) ) continue;
				result.Add( i );
				break;
			}
		}
		_blockFragments[b] = result;
		return result;
	}

	Vector3[] Middles( int i )
	{
		if ( _middles[i] is not null ) return _middles[i];

		var model = _renderers[i].Model;
		var vertices = model.GetVertices();
		var indices = model.GetIndices();
		var start = model.GetIndexStart( _fragments[i] );
		var first = model.GetBaseVertex( _fragments[i] );
		var middles = new Vector3[model.GetIndexCount( _fragments[i] ) / 3];
		for ( int t = 0; t < middles.Length; t++ )
		{
			var k = start + t * 3;
			middles[t] = (vertices[(int)indices[k] + first].Position + vertices[(int)indices[k + 1] + first].Position + vertices[(int)indices[k + 2] + first].Position) / 3f;
		}
		_middles[i] = middles;
		return middles;
	}

	/// <summary>
	/// Was this point inside a solid block, before anything was cut?
	/// </summary>
	public bool IsInBlock( Vector3 point )
	{
		if ( _blocks.Count == 0 ) return false;

		// Asked a lot around one hole, so keep the blocks there at hand
		if ( _nearBlocks is null || !DestructionMath.Contains( _nearBox, point ) )
		{
			_nearBox = Around( point, 96f );
			_nearBlocks = Overlapping( _blockCells, _wideBlocks, _blockBounds, _nearBox );
		}
		foreach ( var b in _nearBlocks )
		{
			if ( !DestructionMath.Contains( _blockBounds[b], point ) ) continue;
			var inside = true;
			foreach ( var p in Planes( b ) )
				if ( p.x * point.x + p.y * point.y + p.z * point.z > p.w ) { inside = false; break; }
			if ( inside ) return true;
		}
		return false;
	}

	List<int> _nearBlocks;
	BBox _nearBox;

	Vector4[] Planes( int b )
	{
		if ( _blockPlanes[b] is not null ) return _blockPlanes[b];

		var middle = Vector3.Zero;
		var triangles = _blockTriangles[b];
		foreach ( var c in triangles ) middle += c;
		middle /= triangles.Length;

		var planes = new List<Vector4>();
		for ( int k = 0; k + 2 < triangles.Length; k += 3 )
		{
			var normal = DestructionMath.Cross( triangles[k + 1] - triangles[k], triangles[k + 2] - triangles[k] ).Normal;
			if ( normal.Length < 0.5f ) continue;
			if ( DestructionMath.Dot( normal, middle - triangles[k] ) > 0f ) normal = -normal;
			planes.Add( DestructionMath.V4( normal, DestructionMath.Dot( normal, triangles[k] ) ) );
		}
		_blockPlanes[b] = planes.ToArray();
		return _blockPlanes[b];
	}

	/// <summary>
	/// Is there a face the map draws at this point, facing roughly this way? Blocks have sides nobody was meant to
	/// see too, with nothing past them.
	/// </summary>
	public bool IsDrawn( Vector3 point, Vector3 facing )
	{
		RealTimeSince timer = 0;
		if ( Count == 0 || !Read( timer, DestructionMath.Huge ) ) return true;

		var faces = new List<int>();
		foreach ( var i in Overlapping( _fragmentCells, _wideFragments, _bounds, Around( point, 1f ) ) )
		{
			// One that's a piece already counts too. A fragment is everything of one material, often a whole
			// building's walls, and a hole anywhere in it makes all of it a piece: leaving those out made every other
			// wall of the building look as if it had no other side.
			if ( !Build( i, timer, DestructionMath.Huge ) || (_state[i] != Built && _state[i] != Shown) ) continue;
			var mesh = _meshes[i];
			if ( mesh is null ) continue;
			faces.Clear();
			_index.Near( mesh, Transform.Zero, point, 1f, faces );
			foreach ( var index in faces )
			{
				var corners = mesh.GetFaceVertices( mesh.FaceHandleFromIndex( index ) );
				if ( corners.Length < 3 ) continue;
				var a = mesh.GetVertexPosition( corners[0] );
				var b = mesh.GetVertexPosition( corners[1] );
				var c = mesh.GetVertexPosition( corners[2] );
				var n = DestructionMath.Cross( b - a, c - a ).Normal;
				if ( DestructionMath.Dot( n, facing ) < 0.3f || MathF.Abs( DestructionMath.Dot( point - a, n ) ) > 1f ) continue;

				// Inside all its sides (a piece that's been cut can have more than three)
				var inside = true;
				for ( int k = 0; k < corners.Length && inside; k++ )
				{
					var p = mesh.GetVertexPosition( corners[k] );
					var q = mesh.GetVertexPosition( corners[(k + 1) % corners.Length] );
					if ( DestructionMath.Dot( DestructionMath.Cross( q - p, point - p ), n ) < -0.1f ) inside = false;
				}
				if ( inside ) return true;
			}
		}
		return false;
	}

	/// <summary>
	/// The piece with this name, made editable if it wasn't yet - or null.
	/// </summary>
	public MeshComponent Piece( string name )
	{
		var i = Count == 0 ? -1 : _names.IndexOf( name );
		if ( i < 0 ) return null;
		if ( _state[i] != Shown ) MakePieces( name );
		return _pieces[i].IsValid() ? _pieces[i].GetComponent<MeshComponent>() : null;
	}

	/// <summary>
	/// The names of all the pieces made so far, one per line.
	/// </summary>
	public string PieceNames()
	{
		var names = new List<string>();
		for ( int i = 0; i < _names.Count; i++ )
			if ( _state[i] == Shown ) names.Add( _names[i] );
		for ( int b = 0; b < _blockGone.Count; b++ )
			if ( _blockGone[b] ) names.Add( $"{BlockName}{b}" );
		return string.Join( "\n", names );
	}

	/// <summary>
	/// Make the pieces with these names, one per line, unless they're there already.
	/// </summary>
	public void MakePieces( string names )
	{
		RealTimeSince timer = 0;
		if ( Count == 0 || !Read( timer, DestructionMath.Huge ) ) return;

		var wanted = new HashSet<string>( DestructionMath.Split( names, '\n' ) );
		var pieces = new List<int>();
		var blocks = new List<int>();
		for ( int i = 0; i < _names.Count; i++ )
			if ( wanted.Contains( _names[i] ) && Build( i, timer, DestructionMath.Huge ) ) pieces.Add( i );
		for ( int b = 0; b < _blocks.Count; b++ )
			if ( wanted.Contains( $"{BlockName}{b}" ) ) blocks.Add( b );
		Swap( pieces, blocks );
	}

	/// <summary>
	/// Put the map back: every piece gone, and its original showing and solid again.
	/// </summary>
	public void Restore()
	{
		var changed = new List<int>();
		for ( int i = 0; i < _state.Count; i++ )
		{
			if ( _state[i] != Shown ) continue;
			// It's been cut, so it has to be built again
			_index.Forget( _meshes[i] );
			if ( _pieces[i].IsValid() )
			{
				_index.Forget( _pieces[i].GetComponent<MeshComponent>( true )?.Mesh );
				_pieces[i].Destroy();
			}
			_pieces[i] = null;
			_meshes[i] = null;
			_state[i] = New;
			changed.Add( i );
		}
		RestoreBlocks();
		if ( changed.Count == 0 ) return;

		_hiding.Clear();
		Show( changed, true );
		_workWhere = 0;
		for ( int s = 0; s < _shapes.Count; s++ )
		{
			_indices[s] = new List<int>( _original[s] );
			_changedShapes.Add( s );
		}
		UpdateCollision();
	}

	/// <summary>
	/// Put the solid blocks back. Switching the map's collision off and on makes all its shapes again, in the
	/// same order.
	/// </summary>
	void RestoreBlocks()
	{
		var any = false;
		foreach ( var gone in _blockGone ) any |= gone;
		if ( !any ) return;

		var b = 0;
		var s = 0;
		_blockOf.Clear();
		foreach ( var go in CollisionObjects() )
		{
			var collider = go.GetComponent<PhysicsCollider>();
			collider.Enabled = false;
			collider.Enabled = true;
			if ( collider.KeyframeBody is null ) continue;
			foreach ( var shape in collider.KeyframeBody.Shapes )
			{
				if ( shape.IsHullShape && b < _blocks.Count ) { _blocks[b] = shape; _blockOf[shape] = b; _blockGone[b] = false; b++; }
				else if ( shape.IsMeshShape && s < _shapes.Count ) { _shapes[s] = shape; s++; }
			}
		}
	}

	// The piece being built, and how far it's got
	int _building = -1;
	int _buildAt;
	int _buildSlot;
	PolygonMesh _buildMesh;
	List<int> _buildFound;
	Material _buildMaterial;
	bool _buildOld;
	Vector2 _buildScale;
	Vertex[] _buildVertices;
	uint[] _buildIndices;

	/// <summary>
	/// Build a piece's mesh, without showing it. False if the time was up first: carry on with it next time.
	/// </summary>
	bool Build( int i, RealTimeSince timer, float budgetMs )
	{
		if ( _state[i] != New ) return true;
		var renderer = _renderers[i];
		if ( !renderer.IsValid() ) return true;

		var model = renderer.Model;
		var draw = _fragments[i];
		var start = model.GetIndexStart( draw );
		var count = model.GetIndexCount( draw );
		var first = model.GetBaseVertex( draw );
		if ( _building != i )
		{
			if ( timer * 1000f > budgetMs ) return false;
			if ( _building >= 0 ) _index.Forget( _buildMesh );

			_building = i;
			_buildAt = 0;
			_buildMesh = new PolygonMesh();
			_buildSlot = _index.Open( _buildMesh );
			_buildFound = new List<int>();
			_buildVertices = model.GetVertices();
			_buildIndices = model.GetIndices();
			_buildScale = Vector2.One;
			_buildMaterial = model.Materials[draw < model.Materials.Length ? draw : 0];
			// An older game's materials take their light from a lightmap, which a piece hasn't got, and scripts can't
			// read their texture coordinates
			_buildOld = _buildMaterial is not null && _buildMaterial.ShaderName.Contains( "source1" );
			if ( _buildOld )
			{
				var texture = _buildMaterial.GetTexture( "Color" );
				if ( texture is not null ) _buildScale = new Vector2( 4f / texture.Width, 4f / texture.Height );
				_buildMaterial = LitMaterial( _buildMaterial );
			}
		}

		var solid = 0;
		while ( _buildAt < count )
		{
			if ( _buildAt > 0 && timer * 1000f > budgetMs ) return false;

			// A batch of triangles at a time: adding corners costs more the bigger the mesh
			var to = Math.Min( _buildAt + 192, count );
			var positions = new Vector3[to - _buildAt];
			for ( int k = 0; k < positions.Length; k++ ) positions[k] = _buildVertices[(int)_buildIndices[start + _buildAt + k] + first].Position;
			var h = _buildMesh.AddVertices( positions );

			for ( int k = 0; k + 2 < positions.Length; k += 3 )
			{
				var a = positions[k];
				var b = positions[k + 1];
				var c = positions[k + 2];

				// Where it is in the world's collision
				long at;
				if ( _triangles.TryGetValue( TriangleKey( a, b, c ), out at ) )
				{
					_buildFound.Add( (int)(at / 100000000L) );
					_buildFound.Add( (int)(at % 100000000L) );
				}

				var face = _buildMesh.AddFace( h[k], h[k + 1], h[k + 2] );
				var index = int.Parse( face.ToString() );
				if ( index < 0 ) continue;
				var middle = (a + b + c) / 3f;
				_index.Add( _buildSlot, index, middle, MathF.Max( (a - middle).Length, MathF.Max( (b - middle).Length, (c - middle).Length ) ) );
				if ( _buildMaterial is not null ) _buildMesh.SetFaceMaterial( face, _buildMaterial );

				var coords = new List<Vector2>();
				if ( _buildOld )
				{
					var normal = DestructionMath.Cross( b - a, c - a ).Normal;
					coords.Add( WorldTextureCoord( a, normal ) * _buildScale );
					coords.Add( WorldTextureCoord( b, normal ) * _buildScale );
					coords.Add( WorldTextureCoord( c, normal ) * _buildScale );
				}
				else
				{
					for ( int n = 0; n < 3; n++ )
					{
						var uv = _buildVertices[(int)_buildIndices[start + _buildAt + k + n] + first].TexCoord0;
						coords.Add( new Vector2( uv.x, uv.y ) );
					}
				}
				_buildMesh.SetFaceTextureCoords( face, coords );
			}
			_buildAt = to;
		}

		var isWorld = _buildFound.Count / 2 >= count / 6 || IsSolid( i );
		_building = -1;
		if ( isWorld )
		{
			_meshes[i] = _buildMesh;
			_found[i] = _buildFound;
			_state[i] = Built;
		}
		else
		{
			_index.Forget( _buildMesh );
			_state[i] = NotWorld;
		}
		_buildMesh = null;
		_buildVertices = null;
		_buildIndices = null;
		return true;
	}

	/// <summary>
	/// Put built pieces in place of their originals, and take solid blocks out.
	/// </summary>
	void Swap( List<int> pieces, List<int> blocks )
	{
		var swapped = new List<int>();
		foreach ( var i in pieces )
		{
			if ( _state[i] != Built ) continue;

			var go = new GameObject( false, _names[i] );
			go.Flags |= GameObjectFlags.NotSaved;
			go.NetworkMode = NetworkMode.Never;
			go.Tags.Add( "world" );
			var mc = go.AddComponent<MeshComponent>();
			mc.Collision = MeshComponent.CollisionType.Mesh;
			mc.SmoothingAngle = 40f;
			mc.Mesh = _meshes[i];
			go.Enabled = true;
			_pieces[i] = go;
			_state[i] = Shown;
			swapped.Add( i );

			// Out of the world's collision: a triangle with no area is ignored
			var found = _found[i];
			for ( int f = 0; f < found.Count; f += 2 )
			{
				var list = _indices[found[f]];
				var k = found[f + 1];
				list[k + 1] = list[k];
				list[k + 2] = list[k];
				_changedShapes.Add( found[f] );
			}
		}
		foreach ( var b in blocks ) RemoveBlock( b );
		if ( swapped.Count == 0 ) return;

		// The new pieces take a few frames to be drawn. Until then the originals stay, or there'd be a flash of
		// nothing.
		_hiding.AddRange( swapped );
		_hideIn = FramesToDraw;
		UpdateCollision();
	}

	/// <summary>
	/// How many frames it can take before something with a new model is drawn (2 or 3 were seen).
	/// </summary>
	public static readonly int FramesToDraw = 4;
	readonly List<int> _hiding = new();
	int _hideIn;

	/// <summary>
	/// Every frame: hide the originals of pieces that are being drawn by now.
	/// </summary>
	public void Update()
	{
		if ( _hiding.Count == 0 || --_hideIn > 0 ) return;
		Show( _hiding, false );
		_hiding.Clear();
	}

	readonly Dictionary<string, Material> _litMaterials = new();

	/// <summary>
	/// An ordinary material with the same textures, lit like everything else in the scene.
	/// </summary>
	Material LitMaterial( Material original )
	{
		if ( _litMaterials.ContainsKey( original.Name ) ) return _litMaterials[original.Name];

		var lit = Material.Load( "materials/default.vmat" ).CreateCopy( $"destruction {original.Name}" );
		var color = original.GetTexture( "Color" );
		var normal = original.GetTexture( "g_tNormal" );
		if ( color is not null ) lit.Set( "g_tColor", color );
		if ( normal is not null ) lit.Set( "g_tNormal", normal );
		Matte( lit );
		_litMaterials[original.Name] = lit;
		return lit;
	}

	/// <summary>
	/// Make a copy of the default material rough and not metal. As it comes it's smooth and a quarter metal, which
	/// on a wall looks wet, and in a bullet hole like chrome.
	/// </summary>
	public static void Matte( Material material )
	{
		material.Set( "g_flRoughness", 0.9f );
		material.Set( "g_flMetalness", 0f );
	}

	/// <summary>
	/// Where a point is on a texture laid out along the world's axes, in units. That's how older games' maps are
	/// textured unless someone moved it by hand, with four texels to a unit.
	/// </summary>
	public static Vector2 WorldTextureCoord( Vector3 p, Vector3 normal )
	{
		var x = MathF.Abs( normal.x );
		var y = MathF.Abs( normal.y );
		var z = MathF.Abs( normal.z );
		if ( z >= x && z >= y ) return new Vector2( p.x, -p.y );
		return x >= y ? new Vector2( p.y, -p.z ) : new Vector2( p.x, -p.z );
	}

	/// <summary>
	/// On a map with solid blocks: is there something solid right behind these triangles?
	/// </summary>
	bool IsSolid( int i )
	{
		if ( _blocks.Count == 0 ) return false;

		var model = _renderers[i].Model;
		var start = model.GetIndexStart( _fragments[i] );
		var first = model.GetBaseVertex( _fragments[i] );
		var triangles = model.GetIndexCount( _fragments[i] ) / 3;
		foreach ( var t in new int[] { 0, triangles / 2, triangles - 1 } )
		{
			var a = _buildVertices[(int)_buildIndices[start + t * 3] + first].Position;
			var b = _buildVertices[(int)_buildIndices[start + t * 3 + 1] + first].Position;
			var c = _buildVertices[(int)_buildIndices[start + t * 3 + 2] + first].Position;
			var normal = DestructionMath.Cross( b - a, c - a ).Normal;
			if ( IsInBlock( (a + b + c) / 3f - normal * 0.5f ) ) return true;
		}
		return false;
	}

	/// <summary>
	/// Show or hide fragments of the map, by moving them far away. (Taking one out of the list would give the ones
	/// after it the wrong triangles.) A renderer only notices when it's switched off and on.
	/// </summary>
	void Show( List<int> fragments, bool show )
	{
		var renderers = new HashSet<AggregateRenderer>();
		foreach ( var i in fragments )
			if ( _renderers[i].IsValid() ) renderers.Add( _renderers[i] );

		foreach ( var renderer in renderers )
		{
			var node = renderer.Serialize();
			foreach ( var i in fragments )
				if ( _renderers[i] == renderer ) node["Fragments"][_fragments[i]]["LocalTransform"]["Position"] = show ? "0,0,0" : "0,0,-100000";
			renderer.DeserializeImmediately( node.AsObject() );
			renderer.Enabled = false;
			renderer.Enabled = true;
		}
	}

	void UpdateCollision()
	{
		foreach ( var s in _changedShapes )
			if ( _shapes[s].IsValid() ) _shapes[s].UpdateMesh( _corners[s], _indices[s] );
		_changedShapes.Clear();
	}

	/// <summary>
	/// The same for a triangle whatever order its corners are in: their sum, rounded. (Off the grid a bit, because
	/// maps put things on it, where the last digit would decide which way it's rounded.)
	/// </summary>
	static Vector3 TriangleKey( Vector3 a, Vector3 b, Vector3 c ) => (a + b + c + new Vector3( 0.06f, 0.06f, 0.06f )).SnapToGrid( 0.25f );
}
