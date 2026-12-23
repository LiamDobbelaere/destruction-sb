//
// What's held up and what isn't. The space around some damage is a grid of cells, and from a broken edge it's
// followed cell by cell what connects to what, evenly outwards. If that comes to an end, it was all there is of it: it
// isn't connected to anything, and falls. If it gets far enough, it's held.
//
// On the way it counts how many cells it's passing through at once. If that gets down to a few after a lot of them, and
// then it goes on, that's a neck: too thin to hold up everything before it - the tip of a spike against a ceiling, or
// a strip between two holes.
//
// Whether a cell has something in it is only found out when it's needed, with rays through the middle of its row of
// cells, along each axis. Physics is a lot faster at that than going through faces in script.
//
// A laser's cut is much thinner than a cell, so the grid can't see it. Those are given to it: it never goes from one
// cell to another through one.
//
// (It only says what's loose. WorldDestruction decides where to look and what to do about it.)
//

public sealed class DestructionGrid
{
	public const int Size = 96;

	/// <summary>Following this many cells without coming to an end means it's held.</summary>
	public int FarEnough = 1000;
	/// <summary>
	/// The most cells across a neck, how many it needs to have before it for each of those, and how much wider that has
	/// to have been: a pillar that's as thin everywhere is fine.
	/// </summary>
	const int MostNeck = 24;
	const int NeckHolds = 12;
	const float NeckNarrows = 2.5f;

	const int Empty = -1;
	const int Unknown = 0;
	const int Full = 1;

	// What's in each cell. Above Full, it's the number of the last thing followed through it.
	readonly int[] _cells = new int[Size * Size * Size];
	readonly bool[] _rows = new bool[Size * Size * 3];
	readonly int[] _around = new int[26];
	SceneTrace _trace;
	Vector3 _origin;
	public float Cell;
	/// <summary>Knows the map's solid blocks, if it has any.</summary>
	public DestructionCompiledMap Map;

	public DestructionGrid()
	{
		var n = 0;
		for ( int z = -1; z <= 1; z++ )
			for ( int y = -1; y <= 1; y++ )
				for ( int x = -1; x <= 1; x++ )
				{
					if ( x == 0 && y == 0 && z == 0 ) continue;
					_around[n] = (z * Size + y) * Size + x;
					n++;
				}
	}

	public void Start( SceneTrace trace, Vector3 centre, float cell, int farEnough )
	{
		FarEnough = farEnough;
		_cutSides.Clear(); _cutEnds.Clear(); _cutsNear.Clear();
		Array.Clear( _cells, 0, _cells.Length );
		Array.Clear( _rows, 0, _rows.Length );
		_trace = trace;
		Cell = cell;
		// (Off the round numbers maps are made of, so walls aren't right between two cells)
		_origin = centre.SnapToGrid( cell ) - new Vector3( 1f, 1f, 1f ) * (cell * Size * 0.5f + 0.37f);
		_id = Full;
	}

	/// <summary>
	/// The cell a point is in, or -1 outside the grid.
	/// </summary>
	public int At( Vector3 point )
	{
		var p = (point - _origin) / Cell;
		if ( p.x < 1f || p.y < 1f || p.z < 1f || p.x >= Size - 1 || p.y >= Size - 1 || p.z >= Size - 1 ) return -1;
		return ((int)p.z * Size + (int)p.y) * Size + (int)p.x;
	}

	public Vector3 Middle( int cell ) => _origin + new Vector3( cell % Size + 0.5f, cell / Size % Size + 0.5f, cell / (Size * Size) + 0.5f ) * Cell;

	bool IsFull( int cell )
	{
		var what = _cells[cell];
		if ( what != Unknown ) return what > 0;
		var x = cell % Size;
		var y = cell / Size % Size;
		var z = cell / (Size * Size);
		if ( !_rows[z * Size + y] ) TraceRow( z * Size + y, y * Size + z * Size * Size, 1, new Vector3( 1f, 0f, 0f ) );
		if ( !_rows[(Size + z) * Size + x] ) TraceRow( (Size + z) * Size + x, x + z * Size * Size, Size, new Vector3( 0f, 1f, 0f ) );
		if ( !_rows[(Size * 2 + y) * Size + x] ) TraceRow( (Size * 2 + y) * Size + x, x + y * Size, Size * Size, new Vector3( 0f, 0f, 1f ) );
		if ( _cells[cell] != Unknown ) return true;
		_cells[cell] = Empty;
		return false;
	}

	/// <summary>
	/// Fill the cells of a row where there's a surface, there and back: rays only see the front of one.
	/// </summary>
	void TraceRow( int row, int first, int step, Vector3 way )
	{
		_rows[row] = true;
		var start = Middle( first ) - way * Cell * 0.5f;
		var length = Cell * Size;
		for ( int pass = 0; pass < 2; pass++ )
		{
			var at = 0f;
			for ( int i = 0; i < 128 && at < length; i++ )
			{
				var from = pass == 0 ? start + way * at : start + way * (length - at);
				var tr = pass == 0 ? Trace( from, start + way * length ) : Trace( from, start );
				if ( !tr.Hit ) break;

				// Solid blocks are full all the way through. How far that is comes from the block itself: finding out
				// by trying again a cell further on, and again, was most of the work on a map made of blocks.
				var through = 0f;
				if ( tr.StartedSolid )
				{
					through = Map is null ? -1f : Map.ThroughBlock( tr.Shape, from, pass == 0 ? way : -way );
					if ( through < 0f ) through = Cell;
				}
				else at += tr.Distance;

				var k = (int)((pass == 0 ? at : length - at) / Cell);
				var last = (int)((pass == 0 ? at + through : length - at - through) / Cell);
				var lo = Math.Max( Math.Min( k, last ), 0 );
				var hi = Math.Min( Math.Max( k, last ), Size - 1 );
				for ( int c = lo; c <= hi; c++ )
					if ( _cells[first + step * c] <= Unknown ) _cells[first + step * c] = Full;
				at += through + 0.2f;
			}
		}
	}

	/// <summary>(A method that traces can't be compiled, so it's only this one.)</summary>
	SceneTraceResult Trace( Vector3 from, Vector3 to ) => _trace.Ray( from, to ).Run();

	// The cuts: for each, the planes of its flat side and its four edges (facing out), and which ones are near a cell
	readonly List<Vector3> _cutSides = new();
	readonly List<float> _cutEnds = new();
	readonly Dictionary<int, List<int>> _cutsNear = new();

	/// <summary>
	/// Add a cut: the start and end of the beam where it began, and where it got to.
	/// </summary>
	public void AddCut( Vector3 a0, Vector3 a1, Vector3 b0, Vector3 b1 )
	{
		var middle = (a0 + a1 + b0 + b1) * 0.25f;
		var half = Cell * Size * 0.5f;
		var away = middle - _origin - new Vector3( half, half, half );
		var reach = half + MathF.Max( (a0 - b1).Length, (a1 - b0).Length );
		if ( MathF.Abs( away.x ) > reach || MathF.Abs( away.y ) > reach || MathF.Abs( away.z ) > reach ) return;

		var n = DestructionMath.Cross( a1 - a0 + b1 - b0, b0 - a0 + b1 - a1 ).Normal;
		if ( n.Length < 0.5f ) return;

		var number = _cutSides.Count / 5;
		_cutSides.Add( n );
		_cutEnds.Add( DestructionMath.Dot( n, middle ) );
		var ring = new Vector3[] { a0, a1, b1, b0 };
		for ( int i = 0; i < 4; i++ )
		{
			var side = DestructionMath.Cross( n, ring[(i + 1) % 4] - ring[i] ).Normal;
			if ( DestructionMath.Dot( side, ring[i] - middle ) < 0f ) side = -side;
			_cutSides.Add( side );
			// (A little over, so there's no way between one and the next)
			_cutEnds.Add( DestructionMath.Dot( side, ring[i] ) + 1f );
		}

		// Every cell a step through it could start or end in
		var along = (a1 - a0 + b1 - b0).Normal;
		var across = DestructionMath.Cross( n, along );
		var from = Vector2.Zero;
		var to = Vector2.Zero;
		foreach ( var p in ring )
		{
			var at = new Vector2( DestructionMath.Dot( p - middle, along ), DestructionMath.Dot( p - middle, across ) );
			from = Vector2.Min( from, at );
			to = Vector2.Max( to, at );
		}
		var step = Cell * 0.7f;
		for ( var x = from.x - Cell; x < to.x + Cell + step; x += step )
			for ( var y = from.y - Cell; y < to.y + Cell + step; y += step )
				for ( int side = -1; side <= 1; side++ )
				{
					var cell = At( middle + along * x + across * y + n * (side * Cell * 0.6f) );
					if ( cell < 0 ) continue;
					if ( !_cutsNear.ContainsKey( cell ) ) _cutsNear[cell] = new List<int>();
					var near = _cutsNear[cell];
					if ( near.Count == 0 || near[near.Count - 1] != number ) near.Add( number );
				}
	}

	/// <summary>
	/// Is there a cut between a point in one cell and a point in another?
	/// </summary>
	bool IsCut( int a, Vector3 from, int b, Vector3 to )
	{
		if ( _cutsNear.ContainsKey( a ) && AnyBetween( _cutsNear[a], from, to ) ) return true;
		return b != a && _cutsNear.ContainsKey( b ) && AnyBetween( _cutsNear[b], from, to );
	}

	bool AnyBetween( List<int> cuts, Vector3 from, Vector3 to )
	{
		foreach ( var number in cuts )
		{
			var i = number * 5;
			var f = DestructionMath.Dot( _cutSides[i], from ) - _cutEnds[i];
			var t = DestructionMath.Dot( _cutSides[i], to ) - _cutEnds[i];
			if ( (f > 0f) == (t > 0f) ) continue;
			var p = from + (to - from) * (f / (f - t));
			if ( DestructionMath.Dot( _cutSides[i + 1], p ) <= _cutEnds[i + 1] && DestructionMath.Dot( _cutSides[i + 2], p ) <= _cutEnds[i + 2]
				&& DestructionMath.Dot( _cutSides[i + 3], p ) <= _cutEnds[i + 3] && DestructionMath.Dot( _cutSides[i + 4], p ) <= _cutEnds[i + 4] ) return true;
		}
		return false;
	}

	// What's being followed: the front it's got to, the next one, and everywhere it's been
	int _id;
	List<int> _front = new();
	List<int> _nextFront = new();
	int _frontAt;
	readonly List<int> _been = new();
	float _thinnest;
	int _widest;

	/// <summary>The cells of the thinnest neck it goes through, if it goes through any.</summary>
	public readonly List<int> Necks = new();
	/// <summary>Everywhere it's been.</summary>
	public List<int> Been => _been;
	/// <summary>Did it get far enough to be held?</summary>
	public bool IsHeld;

	/// <summary>
	/// A cell with something in it at this point or right next to it, or -1. On the same side of any cuts, unless
	/// they don't matter.
	/// </summary>
	public int Near( Vector3 point, bool anySide = false )
	{
		var cell = At( point );
		if ( cell < 0 ) return cell;
		anySide |= _cutsNear.Count == 0;
		if ( IsFull( cell ) && (anySide || !IsCut( cell, point, cell, Middle( cell ) )) ) return cell;
		var result = -1;
		var nearest = DestructionMath.Huge;
		foreach ( var step in _around )
		{
			if ( !IsFull( cell + step ) ) continue;
			var distance = (Middle( cell + step ) - point).Length;
			if ( distance >= nearest ) continue;
			if ( !anySide && IsCut( cell, point, cell + step, Middle( cell + step ) ) ) continue;
			nearest = distance;
			result = cell + step;
		}
		return result;
	}

	/// <summary>
	/// The number of what was last followed through a cell, or 0.
	/// </summary>
	public int What( int cell ) => cell >= 0 && _cells[cell] > Full ? _cells[cell] : 0;

	public int Id => _id;

	public void Follow( int cell )
	{
		_id++;
		IsHeld = false;
		_thinnest = NeckHolds;
		_widest = 0;
		_front.Clear(); _nextFront.Clear(); _been.Clear(); Necks.Clear();
		_frontAt = 0;
		_cells[cell] = _id;
		_front.Add( cell );
		_been.Add( cell );
	}

	/// <summary>
	/// Carry on following it. True when it's clear what it is, false if the time was up first.
	/// </summary>
	public bool Go( RealTimeSince timer, float budgetMs )
	{
		var cuts = _cutsNear.Count > 0;
		while ( true )
		{
			for ( ; _frontAt < _front.Count; _frontAt++ )
			{
				// (After every cell: finding out what's around one can take a hundred traces)
				if ( timer * 1000f > budgetMs ) return false;
				var cell = _front[_frontAt];
				var x = cell % Size;
				var y = cell / Size % Size;
				if ( x == 0 || y == 0 || x == Size - 1 || y == Size - 1 || cell < Size * Size || cell >= Size * Size * (Size - 1) )
				{
					IsHeld = true;
					return true;
				}
				foreach ( var step in _around )
				{
					var n = cell + step;
					var what = _cells[n];
					if ( what == Empty || what == _id ) continue;
					if ( what == Unknown && !IsFull( n ) ) continue;
					if ( cuts && IsCut( cell, Middle( cell ), n, Middle( n ) ) ) continue;
					_cells[n] = _id;
					_nextFront.Add( n );
					_been.Add( n );
				}
			}
			if ( _nextFront.Count == 0 )
			{
				// (It gets narrower towards its end too)
				Necks.Clear();
				return true;
			}
			if ( _been.Count > FarEnough )
			{
				IsHeld = true;
				return true;
			}

			var before = _been.Count - _nextFront.Count;
			_widest = Math.Max( _widest, _nextFront.Count );
			if ( _nextFront.Count <= MostNeck && _nextFront.Count * NeckNarrows <= _widest && before > _thinnest * _nextFront.Count )
			{
				_thinnest = before / (float)_nextFront.Count;
				Necks.Clear();
				Necks.AddRange( _nextFront );
			}
			var done = _front;
			_front = _nextFront;
			_nextFront = done;
			_nextFront.Clear();
			_frontAt = 0;
			if ( timer * 1000f > budgetMs ) return false;
		}
	}
}
