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
// Every machine makes its own pieces when a hole is applied, from the same map, so they match. They aren't
// networked. They're known by name - the model and fragment they came from - because objects made on each machine
// have different ids.
//

public sealed class DestructionCompiledMap
{
	/// <summary>
	/// Tags of parts of a map's collision that aren't something to make a hole in.
	/// </summary>
	public static readonly string[] NotSolid = { "clipping", "source1_sky", "water" };

	public const string PieceName = "destruction piece ";

	readonly Scene _scene;
	bool _ready;

	// The map's fragments, as parallel lists
	readonly List<AggregateRenderer> _renderers = new();
	readonly List<int> _fragments = new();
	readonly List<BBox> _bounds = new();
	readonly List<string> _names = new();
	readonly List<GameObject> _pieces = new();
	// 0 not looked at yet, 1 a piece of its own now, 2 not part of the world's collision (a prop)
	readonly List<int> _state = new();

	// The world's collision: its shape and triangles, and where each triangle is by a key made of its corners
	readonly List<PhysicsShape> _shapes = new();
	readonly List<List<Vector3>> _corners = new();
	readonly List<List<int>> _indices = new();
	readonly List<List<int>> _original = new();
	readonly Dictionary<long, int> _triangles = new();

	// The world's solid blocks, if it has any: the shape (null once it's been taken out), its bounds, its
	// corners three to a triangle, and the planes around it, worked out when first needed
	readonly List<PhysicsShape> _blocks = new();
	readonly List<bool> _blockGone = new();
	readonly List<BBox> _blockBounds = new();
	readonly List<Vector3[]> _blockTriangles = new();
	readonly List<Vector4[]> _blockPlanes = new();
	const string BlockName = "block ";

	// The middle of each triangle of a fragment, worked out when first needed
	readonly List<Vector3[]> _middles = new();

	public DestructionCompiledMap( Scene scene )
	{
		_scene = scene;
	}

	/// <summary>
	/// How many fragments the map has. None when it isn't compiled.
	/// </summary>
	public int Count
	{
		get
		{
			Read();
			return _fragments.Count;
		}
	}

	/// <summary>
	/// Is this one of the map's own collision objects, not a piece?
	/// </summary>
	public bool IsWhole( GameObject go )
	{
		if ( !go.IsValid() || Count == 0 ) return false;
		return CollisionObjects().Contains( go );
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
	/// List the map's fragments and collision triangles, once the map has loaded.
	/// </summary>
	void Read()
	{
		if ( _ready ) return;

		// May have been here before the map finished loading
		_shapes.Clear(); _corners.Clear(); _indices.Clear(); _original.Clear(); _triangles.Clear();
		_blocks.Clear(); _blockGone.Clear(); _blockBounds.Clear(); _blockTriangles.Clear(); _blockPlanes.Clear();

		foreach ( var go in CollisionObjects() )
		{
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
					_blocks.Add( shape );
					_blockGone.Add( false );
					_blockBounds.Add( BBox.FromPoints( corners ) );
					_blockTriangles.Add( triangles );
					_blockPlanes.Add( null );
					continue;
				}

				var slot = _shapes.Count;
				var list = new List<int>();
				foreach ( var i in indices ) list.Add( (int)i );
				for ( int k = 0; k + 2 < list.Count; k += 3 )
				{
					var key = TriangleKey( corners[list[k]], corners[list[k + 1]], corners[list[k + 2]] );
					_triangles[key] = slot * 10000000 + k;
				}
				_shapes.Add( shape );
				_corners.Add( new List<Vector3>( corners ) );
				_indices.Add( list );
				_original.Add( new List<int>( list ) );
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
				var bounds = fragments[i]["Bounds"];
				_renderers.Add( renderer );
				_fragments.Add( i );
				_bounds.Add( new BBox( Vector3.Parse( bounds["Mins"].ToString() ), Vector3.Parse( bounds["Maxs"].ToString() ) ) );
				_names.Add( $"{PieceName}{model.Name} {i}" );
				_pieces.Add( null );
				_state.Add( 0 );
				_middles.Add( null );
			}
		}
		_ready = _fragments.Count > 0;
	}

	/// <summary>
	/// Make every piece of the map that reaches into this sphere editable. True if any weren't yet. With a
	/// budget, it stops when that's spent - call it again until it returns false.
	/// </summary>
	public bool Prepare( Vector3 centre, float reach, float budgetMs = 0f )
	{
		Read();
		RealTimeSince timer = 0;
		var box = new BBox( centre - new Vector3( reach, reach, reach ), centre + new Vector3( reach, reach, reach ) );

		var blocks = new List<int>();
		for ( int b = 0; b < _blocks.Count; b++ )
			if ( !_blockGone[b] && _blockBounds[b].Overlaps( box ) ) blocks.Add( b );

		var changed = false;
		for ( int i = 0; i < _bounds.Count; i++ )
		{
			if ( _state[i] != 0 || (!_bounds[i].Overlaps( box ) && !IsOnBlock( i, blocks )) ) continue;
			changed |= Convert( i );
			// The blocks wait until all their pieces are there
			if ( changed && budgetMs > 0f && timer * 1000f > budgetMs )
			{
				_collisionChanged = true;
				return true;
			}
		}

		foreach ( var b in blocks ) RemoveBlock( b );
		if ( changed || _collisionChanged ) UpdateCollision();
		return changed || blocks.Count > 0;
	}

	bool _collisionChanged;

	void RemoveBlock( int b )
	{
		if ( _blockGone[b] ) return;
		_blockGone[b] = true;
		if ( _blocks[b].IsValid() ) _blocks[b].Remove();
		_blocks[b] = null;
	}

	/// <summary>
	/// Does this fragment have a triangle on one of these blocks?
	/// </summary>
	bool IsOnBlock( int i, List<int> blocks )
	{
		foreach ( var b in blocks )
		{
			var box = _blockBounds[b].Grow( 1f );
			if ( !_bounds[i].Overlaps( box ) ) continue;
			foreach ( var middle in Middles( i ) )
				if ( box.Contains( middle ) ) return true;
		}
		return false;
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
	/// Does the map say what's solid, with blocks?
	/// </summary>
	public bool HasBlocks => _blocks.Count > 0;

	/// <summary>
	/// Say where <see cref="IsInBlock"/> is going to be asked about, so it only looks at the blocks there.
	/// </summary>
	public void LookAround( Vector3 centre, float reach )
	{
		_near.Clear();
		var box = new BBox( centre - new Vector3( reach, reach, reach ), centre + new Vector3( reach, reach, reach ) );
		for ( int b = 0; b < _blockBounds.Count; b++ )
			if ( _blockBounds[b].Overlaps( box ) ) _near.Add( b );
	}

	readonly List<int> _near = new();

	/// <summary>
	/// Was this point inside a solid block, before anything was cut?
	/// </summary>
	public bool IsInBlock( Vector3 point )
	{
		foreach ( var b in _near )
		{
			if ( !_blockBounds[b].Contains( point ) ) continue;
			var inside = true;
			foreach ( var p in Planes( b ) )
				if ( p.x * point.x + p.y * point.y + p.z * point.z > p.w ) { inside = false; break; }
			if ( inside ) return true;
		}
		return false;
	}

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
			var normal = Vector3.Cross( triangles[k + 1] - triangles[k], triangles[k + 2] - triangles[k] ).Normal;
			if ( normal.Length < 0.5f ) continue;
			if ( Vector3.Dot( normal, middle - triangles[k] ) > 0f ) normal = -normal;
			planes.Add( new Vector4( normal, Vector3.Dot( normal, triangles[k] ) ) );
		}
		_blockPlanes[b] = planes.ToArray();
		return _blockPlanes[b];
	}

	/// <summary>
	/// The piece with this name, made editable if it wasn't yet - or null.
	/// </summary>
	public MeshComponent Piece( string name )
	{
		Read();
		for ( int i = 0; i < _names.Count; i++ )
		{
			if ( _names[i] != name ) continue;
			if ( _state[i] == 0 && Convert( i ) ) UpdateCollision();
			return _pieces[i].IsValid() ? _pieces[i].GetComponent<MeshComponent>() : null;
		}
		return null;
	}

	/// <summary>
	/// The names of all the pieces made so far, one per line.
	/// </summary>
	public string PieceNames()
	{
		var names = new List<string>();
		for ( int i = 0; i < _names.Count; i++ )
			if ( _state[i] == 1 ) names.Add( _names[i] );
		for ( int b = 0; b < _blockGone.Count; b++ )
			if ( _blockGone[b] ) names.Add( $"{BlockName}{b}" );
		return string.Join( "\n", names );
	}

	/// <summary>
	/// Make the pieces with these names, one per line, unless they're there already.
	/// </summary>
	public void MakePieces( string names )
	{
		Read();
		var wanted = new HashSet<string>( names.Split( '\n' ) );
		var changed = false;
		for ( int i = 0; i < _names.Count; i++ )
			if ( _state[i] == 0 && wanted.Contains( _names[i] ) ) changed |= Convert( i );
		for ( int b = 0; b < _blocks.Count; b++ )
			if ( wanted.Contains( $"{BlockName}{b}" ) ) RemoveBlock( b );
		if ( changed ) UpdateCollision();
	}

	/// <summary>
	/// Put the map back: every piece gone, and its original showing and solid again.
	/// </summary>
	public void Restore()
	{
		var changed = false;
		for ( int i = 0; i < _state.Count; i++ )
		{
			if ( _state[i] != 1 ) continue;
			if ( _pieces[i].IsValid() ) _pieces[i].Destroy();
			_pieces[i] = null;
			_state[i] = 0;
			Show( i, true );
			changed = true;
		}
		RestoreBlocks();
		if ( !changed ) return;

		for ( int s = 0; s < _shapes.Count; s++ ) _indices[s] = new List<int>( _original[s] );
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
		foreach ( var go in CollisionObjects() )
		{
			var collider = go.GetComponent<PhysicsCollider>();
			collider.Enabled = false;
			collider.Enabled = true;
			if ( collider.KeyframeBody is null ) continue;
			foreach ( var shape in collider.KeyframeBody.Shapes )
			{
				if ( shape.IsHullShape && b < _blocks.Count ) { _blocks[b] = shape; _blockGone[b] = false; b++; }
				else if ( shape.IsMeshShape && s < _shapes.Count ) { _shapes[s] = shape; s++; }
			}
		}
	}

	bool Convert( int i )
	{
		var renderer = _renderers[i];
		if ( !renderer.IsValid() ) return false;

		var model = renderer.Model;
		var draw = _fragments[i];
		var vertices = model.GetVertices();
		var indices = model.GetIndices();
		var start = model.GetIndexStart( draw );
		var count = model.GetIndexCount( draw );
		var first = model.GetBaseVertex( draw );

		// Its triangles, and where they are in the world's collision
		var positions = new List<Vector3>();
		var found = new List<int>();
		for ( int k = start; k < start + count; k++ ) positions.Add( vertices[(int)indices[k] + first].Position );
		for ( int k = 0; k + 2 < count; k += 3 )
		{
			var key = TriangleKey( positions[k], positions[k + 1], positions[k + 2] );
			if ( _triangles.ContainsKey( key ) ) found.Add( _triangles[key] );
		}
		if ( found.Count * 3 < count / 2 && !IsSolid( positions ) )
		{
			_state[i] = 2;
			return false;
		}

		var material = model.Materials[draw < model.Materials.Length ? draw : 0];
		// An older game's materials take their light from a lightmap, which a piece hasn't got, and scripts can't
		// read their texture coordinates
		var old = material is not null && material.ShaderName.Contains( "source1" );
		var scale = Vector2.One;
		if ( old )
		{
			var texture = material.GetTexture( "Color" );
			if ( texture is not null ) scale = new Vector2( 4f / texture.Width, 4f / texture.Height );
			material = LitMaterial( material );
		}

		var mesh = new PolygonMesh();
		var h = mesh.AddVertices( positions.ToArray() );
		for ( int k = 0; k + 2 < count; k += 3 )
		{
			var face = mesh.AddFace( h[k], h[k + 1], h[k + 2] );
			if ( material is not null ) mesh.SetFaceMaterial( face, material );
			var coords = new List<Vector2>();
			var normal = old ? Vector3.Cross( positions[k + 1] - positions[k], positions[k + 2] - positions[k] ).Normal : Vector3.Zero;
			for ( int c = 0; c < 3; c++ )
			{
				if ( old )
				{
					coords.Add( WorldTextureCoord( positions[k + c], normal ) * scale );
					continue;
				}
				var uv = vertices[(int)indices[start + k + c] + first].TexCoord0;
				coords.Add( new Vector2( uv.x, uv.y ) );
			}
			mesh.SetFaceTextureCoords( face, coords );
		}

		var go = new GameObject( false, _names[i] );
		go.Flags |= GameObjectFlags.NotSaved;
		go.NetworkMode = NetworkMode.Never;
		go.Tags.Add( "world" );
		var mc = go.AddComponent<MeshComponent>();
		mc.Collision = MeshComponent.CollisionType.Mesh;
		mc.SmoothingAngle = 40f;
		mc.Mesh = mesh;
		go.Enabled = true;

		_pieces[i] = go;
		_state[i] = 1;
		Show( i, false );

		// Out of the world's collision: a triangle with no area is ignored
		foreach ( var at in found )
		{
			var list = _indices[at / 10000000];
			var k = at % 10000000;
			list[k + 1] = list[k];
			list[k + 2] = list[k];
		}
		return true;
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
		_litMaterials[original.Name] = lit;
		return lit;
	}

	/// <summary>
	/// Where a point is on a texture laid out along the world's axes, in units. That's how older games' maps are
	/// textured unless someone moved it by hand, with four texels to a unit.
	/// </summary>
	static Vector2 WorldTextureCoord( Vector3 p, Vector3 normal )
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
	bool IsSolid( List<Vector3> corners )
	{
		if ( _blocks.Count == 0 ) return false;
		var triangles = corners.Count / 3;
		foreach ( var t in new int[] { 0, triangles / 2, triangles - 1 } )
		{
			var a = corners[t * 3];
			var normal = Vector3.Cross( corners[t * 3 + 1] - a, corners[t * 3 + 2] - a ).Normal;
			var middle = (a + corners[t * 3 + 1] + corners[t * 3 + 2]) / 3f;
			if ( _scene.Trace.Ray( middle + normal, middle - normal ).WithTag( "world" ).WithoutTags( NotSolid ).Run().Hit ) return true;
		}
		return false;
	}

	/// <summary>
	/// Show or hide a fragment of the map, by moving it far away. (Taking it out of the list would give the ones
	/// after it the wrong triangles.) The renderer only notices when it's switched off and on.
	/// </summary>
	void Show( int i, bool show )
	{
		var renderer = _renderers[i];
		if ( !renderer.IsValid() ) return;

		var node = renderer.Serialize();
		node["Fragments"][_fragments[i]]["LocalTransform"]["Position"] = show ? "0,0,0" : "0,0,-100000";
		renderer.DeserializeImmediately( node.AsObject() );
		renderer.Enabled = false;
		renderer.Enabled = true;
	}

	void UpdateCollision()
	{
		_collisionChanged = false;
		for ( int s = 0; s < _shapes.Count; s++ )
			if ( _shapes[s].IsValid() ) _shapes[s].UpdateMesh( _corners[s], _indices[s] );
	}

	/// <summary>
	/// A number for a triangle made of its corners, whatever order they're in.
	/// </summary>
	static long TriangleKey( Vector3 a, Vector3 b, Vector3 c ) => CornerKey( a ) + CornerKey( b ) + CornerKey( c );

	static long CornerKey( Vector3 p )
	{
		var x = (long)MathF.Round( p.x * 4f );
		var y = (long)MathF.Round( p.y * 4f );
		var z = (long)MathF.Round( p.z * 4f );
		var k = x * 73856093L + y * 19349663L + z * 83492791L;
		return k * k % 1000000007L * 1000003L + k;
	}
}
