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
// (It only says what's loose. WorldDestruction decides where to look and what to do about it.)
//

public sealed class DestructionGrid
{
	public const int Size = 96;

	/// <summary>Following this many cells without coming to an end means it's held.</summary>
	const int FarEnough = 1000;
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

	public void Start( SceneTrace trace, Vector3 centre, float cell )
	{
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
				var tr = pass == 0 ? _trace.Ray( start + way * at, start + way * length ).Run() : _trace.Ray( start + way * (length - at), start ).Run();
				if ( !tr.Hit ) break;

				// Solid blocks are full all the way through
				if ( !tr.StartedSolid ) at += tr.Distance;
				var k = (int)((pass == 0 ? at : length - at) / Cell);
				if ( k >= 0 && k < Size && _cells[first + step * k] <= Unknown ) _cells[first + step * k] = Full;
				at += tr.StartedSolid ? Cell : 0.2f;
			}
		}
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
	/// A cell with something in it at this point or right next to it, or -1.
	/// </summary>
	public int Near( Vector3 point )
	{
		var cell = At( point );
		if ( cell < 0 || IsFull( cell ) ) return cell;
		var result = -1;
		var nearest = float.MaxValue;
		foreach ( var step in _around )
		{
			if ( !IsFull( cell + step ) ) continue;
			var distance = Middle( cell + step ).Distance( point );
			if ( distance >= nearest ) continue;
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
		while ( true )
		{
			for ( ; _frontAt < _front.Count; _frontAt++ )
			{
				if ( _frontAt % 8 == 7 && timer * 1000f > budgetMs ) return false;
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
