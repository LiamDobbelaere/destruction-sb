//
// Which faces of a map mesh are near a point. Looking at every face to find the ones near a hole gets slower with
// every hole in it, so each mesh gets an index: each face's bounding sphere, filed by the grid cell its centre is
// in, or in a list of its own when it's big. A face keeps its number in the mesh when others are removed or added,
// so the index is kept up to date as faces are cut and added rather than built again. Each machine keeps its own;
// it only decides which faces to look at.
//
// (Scripts can't put their own types in collections, so it's parallel lists, one slot per mesh.)
//

public sealed class DestructionFaceIndex
{
	const float Cell = 64f;
	readonly Dictionary<PolygonMesh, int> _slots = new();
	readonly List<List<float>> _bounds = new();
	readonly List<Dictionary<long, List<int>>> _cells = new();
	readonly List<List<int>> _large = new();

	/// <summary>
	/// Start an empty index for a mesh, for whoever's building it to fill with <see cref="Add"/>.
	/// </summary>
	public int Open( PolygonMesh mesh )
	{
		var slot = _bounds.Count;
		_slots[mesh] = slot;
		_bounds.Add( new List<float>() );
		_cells.Add( new Dictionary<long, List<int>>() );
		_large.Add( new List<int>() );
		return slot;
	}

	/// <summary>
	/// Forget a mesh that's not used any more.
	/// </summary>
	public void Forget( PolygonMesh mesh )
	{
		if ( mesh is null || !_slots.ContainsKey( mesh ) ) return;
		var slot = _slots[mesh];
		_bounds[slot].Clear();
		_cells[slot].Clear();
		_large[slot].Clear();
		_slots.Remove( mesh );
	}

	/// <summary>
	/// The mesh's slot, filing all its faces if it's new.
	/// </summary>
	int Slot( PolygonMesh mesh, Transform tx )
	{
		if ( _slots.ContainsKey( mesh ) ) return _slots[mesh];

		var slot = Open( mesh );
		var all = new List<int>();
		// (A face's ToString is its number. Scripts can't read its Index.)
		foreach ( var face in mesh.FaceHandles ) all.Add( int.Parse( face.ToString() ) );
		AddFaces( mesh, tx, all );
		return slot;
	}

	/// <summary>
	/// File faces just added to a mesh.
	/// </summary>
	public void AddFaces( PolygonMesh mesh, Transform tx, List<int> faces )
	{
		if ( !_slots.ContainsKey( mesh ) )
		{
			Slot( mesh, tx );
			return;
		}

		var slot = _slots[mesh];
		var corners = new List<Vector3>();
		var same = DestructionMath.IsIdentity( tx );
		foreach ( var index in faces )
		{
			var face = mesh.FaceHandleFromIndex( index );
			if ( mesh.GetFaceEdges( face ).Length < 3 ) continue;

			corners.Clear();
			var centre = Vector3.Zero;
			foreach ( var vert in mesh.GetFaceVertices( face ) )
			{
				var w = mesh.GetVertexPosition( vert );
				if ( !same ) w = DestructionMath.ToWorld( tx, w );
				corners.Add( w );
				centre += w;
			}
			centre /= corners.Count;
			var radius = 0f;
			foreach ( var c in corners ) radius = MathF.Max( radius, (c - centre).Length );
			Add( slot, index, centre, radius );
		}
	}

	public void Add( int slot, int index, Vector3 centre, float radius )
	{
		var bounds = _bounds[slot];
		while ( bounds.Count < index * 4 + 4 ) bounds.Add( -1f );
		bounds[index * 4] = centre.x;
		bounds[index * 4 + 1] = centre.y;
		bounds[index * 4 + 2] = centre.z;
		bounds[index * 4 + 3] = radius;

		if ( radius > Cell * 0.5f )
		{
			_large[slot].Add( index );
			return;
		}

		var cells = _cells[slot];
		var key = CellKey( (int)MathF.Floor( centre.x / Cell ), (int)MathF.Floor( centre.y / Cell ), (int)MathF.Floor( centre.z / Cell ) );
		if ( !cells.ContainsKey( key ) ) cells[key] = new List<int>();
		cells[key].Add( index );
	}

	/// <summary>
	/// Take out a face that's being removed. (Left in its cell, but marked gone.)
	/// </summary>
	public void Remove( PolygonMesh mesh, int index )
	{
		if ( !_slots.ContainsKey( mesh ) ) return;
		var bounds = _bounds[_slots[mesh]];
		if ( index * 4 + 3 < bounds.Count ) bounds[index * 4 + 3] = -1f;
	}

	/// <summary>
	/// The middle of a face that's been filed.
	/// </summary>
	public Vector3 Middle( PolygonMesh mesh, int index )
	{
		var bounds = _bounds[_slots[mesh]];
		return new Vector3( bounds[index * 4], bounds[index * 4 + 1], bounds[index * 4 + 2] );
	}

	/// <summary>
	/// How far a face that's been filed reaches from its middle.
	/// </summary>
	public float Radius( PolygonMesh mesh, int index ) => _bounds[_slots[mesh]][index * 4 + 3];

	/// <summary>
	/// The face with its middle at this point, or -1. It had this number on another machine, and mostly does here too:
	/// not in a mesh that was sent over, which counts its faces again.
	/// </summary>
	public int Find( PolygonMesh mesh, Transform tx, int index, Vector3 middle, HashSet<int> not )
	{
		var slot = Slot( mesh, tx );
		var bounds = _bounds[slot];
		if ( index * 4 + 3 < bounds.Count && bounds[index * 4 + 3] >= 0f && !not.Contains( index ) && (Middle( mesh, index ) - middle).Length < 0.05f ) return index;

		var near = new List<int>();
		Near( mesh, tx, middle, 0f, near );
		var result = -1;
		var nearest = 0.05f;
		foreach ( var i in near )
		{
			var distance = (Middle( mesh, i ) - middle).Length;
			if ( distance >= nearest || not.Contains( i ) ) continue;
			nearest = distance;
			result = i;
		}
		return result;
	}

	public static long CellKey( int x, int y, int z ) => ((long)(x + 32768) << 32) | ((long)(y + 32768) << 16) | (long)(z + 32768);

	/// <summary>
	/// The faces of a mesh that may reach into a sphere, in order.
	/// </summary>
	public void Near( PolygonMesh mesh, Transform tx, Vector3 centre, float radius, List<int> output )
	{
		var slot = Slot( mesh, tx );
		var bounds = _bounds[slot];
		var cells = _cells[slot];

		// Small faces are within half a cell of their centre
		if ( cells.Count > 0 )
		{
			var reach = radius + Cell * 0.5f;
			var x1 = (int)MathF.Floor( (centre.x + reach) / Cell );
			var y1 = (int)MathF.Floor( (centre.y + reach) / Cell );
			var z1 = (int)MathF.Floor( (centre.z + reach) / Cell );
			for ( int x = (int)MathF.Floor( (centre.x - reach) / Cell ); x <= x1; x++ )
				for ( int y = (int)MathF.Floor( (centre.y - reach) / Cell ); y <= y1; y++ )
					for ( int z = (int)MathF.Floor( (centre.z - reach) / Cell ); z <= z1; z++ )
					{
						var key = CellKey( x, y, z );
						if ( !cells.ContainsKey( key ) ) continue;
						foreach ( var index in cells[key] )
							if ( Reaches( bounds, index, centre, radius ) ) output.Add( index );
					}
		}

		foreach ( var index in _large[slot] )
			if ( Reaches( bounds, index, centre, radius ) ) output.Add( index );

		// A number can be used again after its face was removed, and end up listed twice
		output.Sort();
		for ( int i = output.Count - 1; i > 0; i-- )
			if ( output[i] == output[i - 1] ) output.RemoveAt( i );
	}

	static bool Reaches( List<float> bounds, int index, Vector3 centre, float radius )
	{
		var r = bounds[index * 4 + 3];
		if ( r < 0f ) return false;
		return (new Vector3( bounds[index * 4], bounds[index * 4 + 1], bounds[index * 4 + 2] ) - centre).Length <= radius + r + 0.5f;
	}
}
