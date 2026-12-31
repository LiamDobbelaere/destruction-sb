//
// World destruction for the sandbox gamemode.
//
// Explosions, the Destruction toolgun mode, the Cutting Laser, car crashes and bullets make holes in the map's editor meshes
// (MeshComponent). Terrain is left alone: it's a heightmap, far too coarse here (39 units a sample) to dig into.
// Map meshes are open shells - faces nobody can see were deleted - so they can't be cut as solids one by one.
// Instead every hole does two things (see Carving):
//
//  1. Cut: every map face the hole's volume reaches has the volume cut out of it. What's left is the surface with
//     a hole in it - and anything layered behind it, or an older hole's lining, cut too.
//  2. Line: the inside of the hole is added to the map mesh, worked out from the edges the cut left (see
//     DestructionLining). So there's always something behind a hole, even where the map has nothing.
//
// Networking:
//  - The host decides every hole and sends everyone the same small message (position, size, seed). Every
//    machine cuts and lines the map's meshes itself, with the same maths from the same meshes, so they all
//    match. Nothing is network spawned.
//  - Players who join later get the cut map meshes in the scene snapshot, so they need nothing extra.
//  - A map cleanup: the host sends everyone each map mesh as it was.
//
// This is a .csx script, which s&box runs with its own script compiler. It doesn't support everything C# does,
// which is why the code below avoids: GameObjectSystem<T>, generics over its own types, tuples, static fields
// that change, static properties, LINQ Select, and arrays or lists of mesh handles.
//
// It also decides how the code is laid out. A method runs many times faster once the script system has compiled
// it, and some ordinary things stop it from ever doing that (see DestructionMath for the list). So whatever runs
// for every face of a hole keeps clear of those, and each one that's needed has a small method to itself.
//

public sealed class WorldDestruction : GameObjectSystem, Global.IExplosionEvents, ICleanupEvents, Component.INetworkListener
{
	/// <summary>
	/// Turns explosion damage radius into crater radius. A grenade or rocket (256) makes a 64 unit crater.
	/// </summary>
	public const float ExplosionRadiusScale = 0.25f;
	public const float MinRadius = 8f;
	public const float MaxRadius = 128f;

	/// <summary>
	/// How long we're allowed to spend making queued holes each frame, in milliseconds. It's enough for the odd
	/// blast. When more arrive than that can make, they fall behind: then it goes up with how long the next one
	/// has been waiting, to the most there is for it at <see cref="LateSeconds"/>. (Twice as much again hardly
	/// catches up any sooner: slower frames mean fewer of them.)
	/// </summary>
	const float FrameBudgetMs = 12f;
	const float MostBudgetMs = 25f;
	/// <summary>Waiting this long isn't noticed yet, in seconds.</summary>
	const float SoonSeconds = 0.25f;
	const float LateSeconds = 2f;
	/// <summary>For players who want every hole right away, however long the frame takes.</summary>
	const float NoLimitMs = 1000000f;

	/// <summary>
	/// How long to spend each frame getting the map around the players ready to be cut, in milliseconds.
	/// </summary>
	const float WorkBudgetMs = 2.5f;

	/// <summary>
	/// Every scene's system. There can be more than one - loading a mounted map (a Source map, say) builds it
	/// in a scene of its own first - so the current one is looked up by scene. (Scripts can't use
	/// GetSystem&lt;T&gt; on their own types, or have static fields that change.)
	/// </summary>
	static readonly List<GameObjectSystem> _systems = new();

	/// <summary>For tests: how many holes were made, how many probes there are, and what the last blast came from.</summary>
	public static string WatcherReport()
	{
		var system = GetCurrent();
		return system is null ? "0|0|" : $"{system._nextId}|{system._watcher.Count}|{system._watcher.LastBlast}";
	}

	/// <summary>
	/// For tests: how many holes are waiting, how many were made here, how long the last one waited in seconds, and
	/// how long all of them took to make in milliseconds.
	/// </summary>
	public static string QueueReport()
	{
		var system = GetCurrent();
		return system is null ? "0|0|0|0" : $"{system._pendingIds.Count}|{system._applied}|{system._waited}|{system._spentMs}";
	}

	/// <summary>For tests: does the map draw a face here, facing this way?</summary>
	public static bool IsDrawnAt( Vector3 point, Vector3 facing )
	{
		var system = GetCurrent();
		return system is null || system._compiled is null || system._compiled.IsDrawn( point, facing );
	}

	/// <summary>For tests: how thick the map reads at a point on it. <see cref="Solid"/> when it can't be gone through.</summary>
	public static float ThicknessAt( Vector3 point, Vector3 normal )
	{
		var system = GetCurrent();
		return system is null ? 0f : system.MeasureThickness( point, normal );
	}

	public static WorldDestruction GetCurrent()
	{
		var active = Game.ActiveScene;
		foreach ( var system in _systems )
		{
			if ( system.Scene == active && system is WorldDestruction found && !active.IsEditor ) return found;
		}
		return null;
	}

	// Queued blasts and bullet holes, in the order the host sent them. Script types can't be generic arguments, so
	// these are parallel queues rather than a queue of objects:
	//  - blast: A = (position on the surface, radius), B = (surface normal, how deep a crater, or minus the
	//    thickness of the wall it goes through). The same for one in soil.
	//  - bullet hole: A = (position on the surface, radius), B = (surface normal, pit depth, or minus the
	//    thickness of the skin it goes through)
	const int KindBlast = 0;
	const int KindHole = 1;
	const int KindSoil = 2;
	/// <summary>A blast in a hole that's already there.</summary>
	const int KindDeeper = 3;
	/// <summary>A thin spot that is all that holds something up: the outline is what to cut out.</summary>
	const int KindLoose = 4;
	/// <summary>Something that isn't connected to anything: the outline is which faces it's made of.</summary>
	const int KindFree = 5;
	/// <summary>What a laser swept over: the outline is the beam's start and end, before and after.</summary>
	const int KindLaser = 6;
	/// <summary>Something heavy going through a wall: a hole made at once, flat at the height the outline gives.</summary>
	const int KindBreach = 7;
	readonly Queue<int> _pendingKinds = new();
	readonly Queue<int> _pendingIds = new();
	readonly Queue<Vector4> _pendingA = new();
	readonly Queue<Vector4> _pendingB = new();
	readonly Queue<int> _pendingSeeds = new();
	readonly Queue<string> _pendingOutlines = new();
	/// <summary>When each arrived here, to know how far behind we are.</summary>
	readonly Queue<float> _pendingSince = new();
	int _nextId = 1;

	/// <summary>
	/// Turns pieces of a compiled map back into editable meshes as they're hit. Does nothing on other maps.
	/// </summary>
	DestructionCompiledMap _compiled;
	readonly DestructionFaceIndex _index = new();
	/// <summary>
	/// Host: finds the blasts and shots of weapons that don't say so themselves.
	/// </summary>
	DestructionWatcher _watcher;
	int _applied;
	/// <summary>When the last hole that was started arrived, and how long it waited, in seconds.</summary>
	float _blastSince;
	float _waited;
	/// <summary>How long was spent on holes so far, in milliseconds.</summary>
	float _spentMs;

	/// <summary>
	/// Host: each map mesh that's been cut, as it was before that, so a cleanup can put it back. (Nothing for the
	/// pieces of a compiled map, which has its originals.)
	/// </summary>
	readonly Dictionary<MeshComponent, string> _originals = new();

	/// <summary>
	/// How long the last blast's steps took, for tuning.
	/// </summary>
	public string LastTimings;

	bool _warmedUp;

	public WorldDestruction( Scene scene ) : base( scene )
	{
		_systems.Add( this );
		_compiled = new DestructionCompiledMap( scene, _index );
		_watcher = new DestructionWatcher( scene );
		_instant = ReadInstant();
		Listen( GameObjectSystem.Stage.StartUpdate, 0, ProcessQueue, "WorldDestruction" );
	}

	public override void Dispose()
	{
		// Don't keep the scene alive after it's gone
		_systems.Remove( this );
		base.Dispose();
	}

	//
	// On or off. Off when a map loads - an admin turns it on for that map from the spawn menu (World >
	// World Destruction). The host decides every blast and bullet hole, so it's the one that has to know; it
	// tells everyone else too, for the menu.
	//

	bool _enabled;

	/// <summary>
	/// Is world destruction on for this map?
	/// </summary>
	public static bool IsEnabled() => GetCurrent()?._enabled ?? false;

	/// <summary>
	/// Turn world destruction on or off for this map. Admins only.
	/// </summary>
	[Rpc.Host]
	public static void SetEnabled( bool enabled )
	{
		if ( !Permissions.Has( Rpc.Caller, Permissions.Admin ) ) return;
		BroadcastEnabled( enabled );
	}

	[Rpc.Broadcast( NetFlags.HostOnly )]
	static void BroadcastEnabled( bool enabled )
	{
		var system = GetCurrent();
		if ( system is null ) return;

		system._enabled = enabled;
		if ( !enabled ) system._watcher.Stop();
		Log.Info( $"WorldDestruction: {(enabled ? "on" : "off")}" );
		if ( enabled && system._compiled.Count == 0 && !system.Scene.GetAllComponents<MeshComponent>().Any( mc => mc.Tags.Has( "world" ) && !mc.Tags.Has( DestructionCompiledMap.Fallen ) ) )
		{
			// An older s&box map (.vpk): the engine draws it itself, and scripts can't get at any of it
			Log.Warning( "WorldDestruction: this map has nothing that can be destroyed" );
			Sandbox.UI.Notices.AddNotice( "block", Color.Orange, "This map can't be destroyed: it's an older kind of map that addons can't change", 8f );
		}
	}

	/// <summary>
	/// Put the map back the way it was: every hole, crater and dent gone. Admins only.
	/// </summary>
	[Rpc.Host]
	public static void RequestRepair()
	{
		if ( !Permissions.Has( Rpc.Caller, Permissions.Admin ) ) return;
		GetCurrent()?.ResetWorld();
	}

	/// <summary>
	/// Someone finished joining: tell them whether it's on.
	/// </summary>
	void Component.INetworkListener.OnActive( Connection channel )
	{
		if ( !Networking.IsHost ) return;

		using ( Rpc.FilterInclude( channel ) )
			BroadcastEnabled( _enabled );

		_joined.Add( channel );
	}

	/// <summary>
	/// Host: players who just finished joining, still to be sent the meshes holes have changed.
	/// </summary>
	readonly List<Connection> _joined = new();

	/// <summary>
	/// Host: send someone who just joined every map mesh that's been cut, as it is now. Joining can take a
	/// while, and the scene snapshot they loaded was taken when they started: holes made since then may have
	/// reached them before it, after it, or not at all. This puts them right; anything after it arrives in
	/// order. Waits for the host's own queue to empty, so nothing it has sent is missing from the meshes.
	/// </summary>
	void SyncJoined()
	{
		if ( _joined.Count == 0 || _pendingIds.Count > 0 || _blastOpen ) return;

		foreach ( var channel in _joined )
		{
			// (The host joins too, but has it all)
			if ( channel is null || !channel.IsActive || channel == Connection.Local ) continue;
			using ( Rpc.FilterInclude( channel ) )
			{
				// Even the ones without a hole: the snapshot has their originals hidden already
				StartSync( _compiled.PieceNames() );
				foreach ( var entry in _originals )
					if ( entry.Key.IsValid() ) SetMesh( MeshKey( entry.Key ), Json.Serialize( entry.Key.Mesh ) );
				foreach ( var light in _craterLights )
					if ( light.IsValid() ) SendCraterLight( light.WorldPosition, light.Radius / 2.5f );
			}
		}
		_joined.Clear();
	}

	/// <summary>
	/// Blow a hole in the world. Host only - clients ask the host (the toolgun mode does this). Does nothing
	/// while world destruction is off.
	/// </summary>
	public static void RequestBlast( Vector3 position, float radius )
	{
		if ( !Networking.IsHost ) return;

		var system = GetCurrent();
		if ( system is null || !system._enabled ) return;

		system.SendBlasts( position, radius.Clamp( MinRadius, MaxRadius ) );
	}

	/// <summary>
	/// More holes than this in <see cref="BarrageSeconds"/> - a meteor storm, a carpet of bombs - and the rest get
	/// simpler ones, that take less than half the time to make.
	/// </summary>
	const int BarrageHoles = 10;
	const float BarrageSeconds = 2f;
	/// <summary>In a blast's outline: make a simple one.</summary>
	const string Simple = "simple";
	/// <summary>Host: when the last holes were sent.</summary>
	readonly Queue<float> _sentAt = new();

	/// <summary>
	/// Host: are there so many holes at once that they should be simple? It's for the host to say, because they have
	/// to be the same for everyone.
	/// </summary>
	bool IsBarrage()
	{
		while ( _sentAt.Count > 0 && Time.Now - _sentAt.Peek() > BarrageSeconds ) _sentAt.Dequeue();
		return _sentAt.Count >= BarrageHoles;
	}

	/// <summary>
	/// Host: find the surfaces a blast reaches - the floor, and the wall next to it - and send a hole in each.
	/// </summary>
	void SendBlasts( Vector3 position, float radius )
	{
		var barrage = IsBarrage();
		var how = barrage ? Simple : "";
		var points = new List<Vector3>();
		var normals = new List<Vector3>();
		var distances = new List<float>();
		var kinds = new List<int>();
		for ( int x = -1; x <= 1; x++ )
			for ( int y = -1; y <= 1; y++ )
				for ( int z = -1; z <= 1; z++ )
				{
					if ( x == 0 && y == 0 && z == 0 ) continue;
					var look = new Vector3( x, y, z ).Normal;
					// (From a little behind it, because it's often right on a surface)
					var tr = TraceMap( position - look * 2f, position + look * radius );
					if ( !tr.Hit || tr.StartedSolid ) continue;

					// Straight at it is nearest
					var straight = TraceMap( position + tr.Normal * 2f, position - tr.Normal * radius );
					if ( straight.Hit && !straight.StartedSolid && DestructionMath.Dot( straight.Normal, tr.Normal ) > 0.95f ) tr = straight;

					var distance = (position - tr.HitPosition).Length;
					var same = -1;
					for ( int i = 0; i < normals.Count; i++ )
						if ( DestructionMath.Dot( normals[i], tr.Normal ) > 0.6f ) same = i;
					if ( same >= 0 && distances[same] <= distance ) continue;
					if ( same < 0 )
					{
						same = points.Count;
						points.Add( default ); normals.Add( default ); distances.Add( 0 ); kinds.Add( KindBlast );
					}
					points[same] = tr.HitPosition;
					normals[same] = tr.Normal;
					distances[same] = distance;
					var mc = tr.GameObject?.GetComponent<MeshComponent>();
					kinds[same] = IsMapMesh( mc ) && !IsOriginalFace( mc, tr.HitPosition, tr.Normal ) ? KindDeeper
						: IsSoil( tr.Surface?.ResourceName ?? "" ) ? KindSoil : KindBlast;
				}

		if ( points.Count == 0 ) Log.Info( $"WorldDestruction: blast at {position} touched nothing" );
		var nearest = 0;
		for ( int i = 1; i < points.Count; i++ )
			if ( distances[i] < distances[nearest] ) nearest = i;
		var sent = new List<Vector4>();
		for ( int i = 0; i < points.Count; i++ )
		{
			// The inside of an old hole faces every way. Only the nearest bit of it counts.
			if ( i != nearest && kinds[i] == KindDeeper ) continue;

			// What's left of it by the time it gets there
			var size = MathF.Sqrt( MathF.Max( radius * radius - distances[i] * distances[i], 0f ) );
			if ( size < MathF.Max( MinRadius, radius * (barrage ? 0.6f : 0.4f) ) - 0.01f ) continue;

			// On the edge of a hole that goes through something? Then it makes that hole wider, the way the hole
			// went - not a new one into the edge, the way the edge faces.
			var wider = kinds[i] == KindDeeper ? ThroughHoleAt( points[i], normals[i] ) : -1;
			if ( wider >= 0 )
			{
				var way = _throughNormal[wider];
				var thick = _throughThick[wider];
				var under = DestructionMath.Dot( _throughAt[wider] - points[i], way );
				var behind = DestructionMath.Dot( position - _throughAt[wider], way ) < -thick * 0.5f;
				var on = behind ? points[i] + way * (under - thick) : points[i] + way * under;
				var facing = behind ? -way : way;

				// (As thick as it is here, if that can be told: the face it's measured from may be gone)
				var here = MeasureThickness( on, facing );
				if ( here <= size * 1.1f ) thick = here;

				// (Unless that side of it is being blasted anyway)
				var done = false;
				for ( int k = 0; k < points.Count; k++ )
					if ( k != i && kinds[k] != KindDeeper && DestructionMath.Dot( normals[k], facing ) > 0.6f ) done = true;
				if ( done ) continue;

				RememberThrough( on, facing, thick, size );
				Send( KindBlast, _nextId++, DestructionMath.V4( on, size ), DestructionMath.V4( facing, -thick ), Game.Random.Int( 1, 2147483646 ), how );
				_sentAt.Enqueue( Time.Now );
				sent.Add( DestructionMath.V4( on, size ) );
				continue;
			}

			var thickness = MeasureThickness( points[i], normals[i] );
			var depth = thickness <= size * 1.1f ? -thickness : size * (kinds[i] == KindSoil ? 0.45f : 0.6f);
			if ( depth < 0f ) RememberThrough( points[i], normals[i], thickness, size );
			Send( kinds[i], _nextId++, DestructionMath.V4( points[i], size ), DestructionMath.V4( normals[i], depth ), Game.Random.Int( 1, 2147483646 ), how );
			_sentAt.Enqueue( Time.Now );
			sent.Add( DestructionMath.V4( points[i], size ) );
		}
		if ( sent.Count == 0 ) return;

		// Look for loose pieces once, around all of it
		var middle = Vector3.Zero;
		foreach ( var hole in sent ) middle += new Vector3( hole.x, hole.y, hole.z );
		middle /= sent.Count;
		var reach = 0f;
		foreach ( var hole in sent ) reach = MathF.Max( reach, (new Vector3( hole.x, hole.y, hole.z ) - middle).Length + hole.w );
		CheckLoose( middle, reach );
	}

	// Host: the holes that went through something - where, which way, through how much and how wide - so a blast on
	// the edge of one can tell it's that. The edge of a hole faces along the wall, and looks solid that way for as
	// far as the wall goes: a blast there dug into the wall sideways, as wide as ever, and lined what it dug - a box
	// of the wall's inside standing out of both sides of it, that grew with every hit.
	readonly List<Vector3> _throughAt = new();
	readonly List<Vector3> _throughNormal = new();
	readonly List<float> _throughThick = new();
	readonly List<float> _throughRadius = new();
	const int MostThroughHoles = 128;

	void RememberThrough( Vector3 position, Vector3 normal, float thickness, float radius )
	{
		if ( _throughAt.Count >= MostThroughHoles )
		{
			_throughAt.RemoveAt( 0 ); _throughNormal.RemoveAt( 0 ); _throughThick.RemoveAt( 0 ); _throughRadius.RemoveAt( 0 );
		}
		_throughAt.Add( position );
		_throughNormal.Add( normal );
		_throughThick.Add( thickness );
		_throughRadius.Add( radius );
	}

	/// <summary>
	/// Host: which hole through something is this the edge of? -1 if none: not inside what one went through, or not
	/// facing across it.
	/// </summary>
	int ThroughHoleAt( Vector3 position, Vector3 normal )
	{
		for ( int i = _throughAt.Count - 1; i >= 0; i-- )
		{
			var way = _throughNormal[i];
			if ( MathF.Abs( DestructionMath.Dot( normal, way ) ) > 0.9f ) continue;
			var from = position - _throughAt[i];
			var under = -DestructionMath.Dot( from, way );
			if ( under < -2f || under > _throughThick[i] + 2f ) continue;
			if ( (from + way * under).Length > _throughRadius[i] * 1.6f + 16f ) continue;
			return i;
		}
		return -1;
	}

	/// <summary>(A method that traces can't be compiled, so every trace of the map goes through this one.)</summary>
	SceneTraceResult TraceMap( Vector3 from, Vector3 to ) => Scene.Trace.Ray( from, to ).WithTag( "world" ).WithoutTags( DestructionCompiledMap.NotSolid ).Run();

	static bool IsSoil( string surface ) => surface.Contains( "grass" ) || surface.Contains( "dirt" ) || surface.Contains( "sand" ) || surface.Contains( "mud" ) || surface.Contains( "gravel" ) || surface.Contains( "snow" );

	[Rpc.Broadcast( NetFlags.HostOnly )]
	static void Send( int kind, int id, Vector4 a, Vector4 b, int seed, string outline )
	{
		var system = GetCurrent();
		if ( system is null ) return;

		system._pendingKinds.Enqueue( kind );
		system._pendingIds.Enqueue( id );
		system._pendingA.Enqueue( a );
		system._pendingB.Enqueue( b );
		system._pendingSeeds.Enqueue( seed );
		system._pendingOutlines.Enqueue( outline );
		system._pendingSince.Enqueue( RealTime.Now );
	}

	void Global.IExplosionEvents.OnExploded( ExplosionEvent e, GameObject explosion )
	{
		// Some explosions are reported two or four times over. Once is enough: each one digs.
		if ( Time.Now - _explodedAt < 0.25f && (e.Position - _exploded).Length < 4f && e.Radius == _explodedRadius ) return;
		_explodedAt = Time.Now;
		_exploded = e.Position;
		_explodedRadius = e.Radius;
		_watcher.NoteBlast( e.Position, e.Radius * ExplosionRadiusScale );
		RequestBlast( e.Position, e.Radius * ExplosionRadiusScale );
	}

	Vector3 _exploded;
	float _explodedAt;
	float _explodedRadius;

	/// <summary>
	/// The map was cleaned up. Runs on every machine.
	/// </summary>
	void ICleanupEvents.OnCleanup( int removedObjects, int restoredObjects ) => ResetWorld();

	/// <summary>
	/// Put every cut mesh back the way the map had it. Only the host knows them all -
	/// someone who joined after a cut never saw the original - so it sends them to everyone.
	/// </summary>
	public void ResetWorld()
	{
		ClearQueue();

		if ( !Networking.IsHost ) return;

		foreach ( var entry in _originals )
		{
			if ( entry.Key.IsValid() && !IsPiece( entry.Key ) ) SetMesh( MeshKey( entry.Key ), entry.Value );
		}
		RestoreCompiled();
		ForgetDamage();
	}

	/// <summary>
	/// Replace a map mesh: with the map's own for a cleanup, or the host's for someone who just joined.
	/// </summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	static void SetMesh( string key, string json )
	{
		var system = GetCurrent();
		if ( system is null ) return;

		var mc = system.FindMesh( key );
		if ( !mc.IsValid() ) return;
		system._index.Forget( mc.Mesh );
		mc.Mesh = Json.Deserialize<PolygonMesh>( json );
		system.Refresh( mc );
	}

	/// <summary>
	/// The map mesh with this key, made editable if it's a part of a compiled map that wasn't yet.
	/// </summary>
	MeshComponent FindMesh( string key )
	{
		if ( key.StartsWith( DestructionCompiledMap.PieceName ) ) return _compiled.Piece( key );

		// (Scripts can't look objects up by id, so search.)
		foreach ( var mc in Scene.GetAllComponents<MeshComponent>() )
			if ( mc.GameObject.Id.ToString() == key ) return mc;
		return null;
	}

	/// <summary>
	/// For someone who just joined: the host's meshes come next. First have the same pieces of a compiled map as
	/// the host. Holes still waiting here are in those meshes already, so making them too would cut them twice.
	/// </summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	static void StartSync( string names )
	{
		var system = GetCurrent();
		if ( system is null ) return;
		system.ClearQueue();
		system.RemoveCraterLights();
		system._compiled.MakePieces( names );
	}

	/// <summary>
	/// Put a compiled map back to its original models, on every machine.
	/// </summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	static void RestoreCompiled()
	{
		var system = GetCurrent();
		if ( system is null ) return;
		// (Someone who's behind still has holes to make from before this)
		system.ClearQueue();
		system._compiled.Restore();
		system.RemoveCraterLights();
		system.RemoveChunks();
	}

	static bool IsPiece( MeshComponent mc ) => mc.GameObject.Name.StartsWith( DestructionCompiledMap.PieceName );

	/// <summary>
	/// What a map mesh is called on every machine: its object's id, or a compiled map's piece's name.
	/// </summary>
	static string MeshKey( MeshComponent mc ) => IsPiece( mc ) ? mc.GameObject.Name : mc.GameObject.Id.ToString();

	/// <summary>
	/// Debugging: every machine logs a summary of the world's meshes. The faces should match between host
	/// and clients. (Someone who joined later can have a few less corners: ones no face uses aren't sent.) (Scripts can't declare console commands, so call it from code.)
	/// </summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	public static void LogWorldChecksum( string label )
	{
		var system = GetCurrent();
		if ( system is null ) return;

		long faces = 0;
		long corners = 0;
		var meshes = 0;
		foreach ( var mc in system.Scene.GetAllComponents<MeshComponent>() )
		{
			if ( !mc.IsValid() || mc.Mesh is null || !mc.Tags.Has( "world" ) || mc.Tags.Has( DestructionCompiledMap.Fallen ) ) continue;
			faces += CountFaces( mc.Mesh );
			corners += CountVertices( mc.Mesh );
			meshes++;
		}
		Log.Info( $"WorldDestruction: [{label}] {faces} faces and {corners} corners in {meshes} meshes, {system._applied} holes applied here" );
	}

	//
	// How fast holes are made on this machine. Everyone makes the same ones in the same order, each at their own
	// pace, so this is up to each player.
	//

	/// <summary>Where this player's choice is kept. (Scripts can't use cookies.)</summary>
	const string InstantFile = "destruction_instant.txt";
	bool _instant;

	static bool ReadInstant()
	{
		try
		{
			return FileSystem.Data.FileExists( InstantFile ) && FileSystem.Data.ReadAllText( InstantFile ) == "1";
		}
		catch ( Exception e )
		{
			Log.Warning( $"WorldDestruction: couldn't read {InstantFile}: {e.Message}" );
			return false;
		}
	}

	/// <summary>
	/// Does this player want every hole at once, rather than a smooth game?
	/// </summary>
	public static bool IsInstant() => GetCurrent()?._instant ?? ReadInstant();

	/// <summary>
	/// Make every hole the moment it's there, or spread them out when there are many. Only for this player.
	/// </summary>
	public static void SetInstant( bool instant )
	{
		FileSystem.Data.WriteAllText( InstantFile, instant ? "1" : "0" );
		var system = GetCurrent();
		if ( system is not null ) system._instant = instant;
	}

	/// <summary>
	/// Are more holes waiting than there's time for? Then there's less dust and rubble: that's for looks, and costs
	/// as much of a frame as the holes do.
	/// </summary>
	bool IsBehind => _pendingIds.Count > 3;

	/// <summary>
	/// How long to spend on holes this frame, in milliseconds.
	/// </summary>
	float HoleBudget()
	{
		if ( _instant ) return NoLimitMs;
		var since = _pendingSince.Count > 0 ? _pendingSince.Peek() : _blastSince;
		var late = ((RealTime.Now - since - SoonSeconds) / (LateSeconds - SoonSeconds)).Clamp( 0f, 1f );
		return FrameBudgetMs + (MostBudgetMs - FrameBudgetMs) * late;
	}

	void ProcessQueue()
	{
		// A hotload brings a fresh, empty list
		if ( !_systems.Contains( this ) ) _systems.Add( this );

		if ( !_warmedUp && !Scene.IsEditor )
		{
			_warmedUp = true;
			WarmUp();
		}

		if ( _compiled.IsGone ) ForgetMap();
		_compiled.Update();
		UpdateStandIns();

		if ( Networking.IsHost && !Scene.IsEditor )
		{
			// Never let these stop the queue below
			try
			{
				WatchBulletImpacts();
				if ( _enabled ) { WatchFast(); WatchWeapons(); }
			}
			catch ( Exception e )
			{
				Log.Warning( $"WorldDestruction: watching for impacts failed: {e.Message}" );
			}
		}

		UpdateDebris();
		UpdateChunks();
		UpdateCarried();
		if ( Networking.IsHost ) { SyncJoined(); CheckLaser(); }
		if ( _pendingIds.Count == 0 && !_blastOpen )
		{
			// (Not while something's on its way through a hole: what comes loose around it would drop in its path)
			if ( Networking.IsHost && Time.Now >= _looseAfter && FindLoose() ) return;
			if ( _enabled ) GetReady();
			return;
		}

		RealTimeSince started = 0;
		var budget = HoleBudget();
		while ( (_pendingIds.Count > 0 || _blastOpen) && started * 1000f < budget )
		{
			if ( _blastOpen )
			{
				BlastNext();
				continue;
			}

			var kind = _pendingKinds.Peek();
			var a = _pendingA.Peek();
			var b = _pendingB.Peek();
			var seed = _pendingSeeds.Peek();
			var position = new Vector3( a.x, a.y, a.z );

			var normal = new Vector3( b.x, b.y, b.z );

			// On a compiled map, the pieces around a hole may still have to be built. Then the hole waits.
			if ( kind == KindLaser )
			{
				if ( !PrepareLaser( _pendingOutlines.Peek(), a.w, b.w > 0f, budget ) ) break;
			}
			else
			{
				var reach = kind == KindLoose || kind == KindFree ? a.w + 4f : kind == KindHole ? a.w * 2f + MathF.Abs( b.w ) + 2f : BlastReach( a.w, b.w );
				if ( !_compiled.Prepare( position, reach, budget ) ) break;
			}

			var id = _pendingIds.Dequeue();
			_pendingKinds.Dequeue();
			_pendingA.Dequeue();
			_pendingB.Dequeue();
			_pendingSeeds.Dequeue();
			var outline = _pendingOutlines.Dequeue();
			_blastSince = _pendingSince.Dequeue();
			_waited = RealTime.Now - _blastSince;

			try
			{
				if ( kind == KindHole ) PunchHole( HoleVolume( position, a.w, normal, b.w, seed ), position, a.w, normal );
				else if ( kind == KindLoose ) DropPiece( position, normal, a.w, b.w, outline );
				else if ( kind == KindFree ) DropFaces( normal, b.w, outline );
				else if ( kind == KindLaser ) CutLaser();
				else
				{
					_breachFloor = NoFloor;
					_breachPast = 0f;
					if ( kind == KindBreach && outline != "" )
					{
						var floors = DestructionMath.Split( outline, ';' );
						_breachFloor = floors[0].ToFloat();
						_breachFloorBehind = floors[1].ToFloat();
						_breachPast = floors[2].ToFloat();
					}
					StartBlast( id, position, a.w, normal, b.w, kind, seed, outline == Simple );
				}
				_applied++;
			}
			catch ( Exception e )
			{
				Log.Warning( $"WorldDestruction: {(kind == KindHole ? "bullet hole" : kind == KindLaser ? "laser cut" : "blast")} {id} failed: {e.Message}" );
			}
		}

		// Laser cuts come in quick succession: their meshes are only rebuilt once for all there was time for
		if ( !_blastOpen && _dirty.Count > 0 ) FinishCut();
		_spentMs += started * 1000f;
	}

	/// <summary>
	/// Another map was loaded into the same scene: start over, turned off again.
	/// </summary>
	void ForgetMap()
	{
		_compiled.Remove();
		RemoveCraterLights();
		RemoveChunks();
		ForgetDamage();
		_compiled = new DestructionCompiledMap( Scene, _index );
		_enabled = false;
		if ( Networking.IsHost ) BroadcastEnabled( false );
	}

	void ClearQueue()
	{
		_laser = null;
		// (What's been cut out so far still has to show)
		_parts.Clear();
		_carveVolume = null;
		_blastOpen = false;
		FinishCut();
		_pendingKinds.Clear();
		_pendingIds.Clear();
		_pendingA.Clear();
		_pendingB.Clear();
		_pendingSeeds.Clear();
		_pendingOutlines.Clear();
		_pendingSince.Clear();
	}

	/// <summary>
	/// Forget every hole there is and any still to be made.
	/// </summary>
	void ForgetDamage()
	{
		ClearQueue();
		_originals.Clear();
		_baseFaces.Clear();
		_recentHoles.Clear();
		_checkPosition.Clear(); _checkRadius.Clear(); _checkTries.Clear();
		_checkSeeds.Clear(); _checkWay.Clear();
		_laserCuts.Clear(); _laserSeeds.Clear();
		_stage = StageNone;
		_wide = false;
		_fine = true;
		_holePosition.Clear(); _holeNormal.Clear(); _holeRadius.Clear(); _holeDepth.Clear(); _holeThickness.Clear(); _holeSeed.Clear();
		_throughAt.Clear(); _throughNormal.Clear(); _throughThick.Clear(); _throughRadius.Clear();
	}

	readonly List<Vector3> _playerPositions = new();
	RealTimeSince _playersAge = 999f;

	/// <summary>
	/// Build the map around the players ahead of the holes they'll make.
	/// </summary>
	void GetReady()
	{
		if ( _playersAge > 0.5f )
		{
			_playersAge = 0;
			_playerPositions.Clear();
			foreach ( var player in Scene.GetAllComponents<Player>() ) _playerPositions.Add( player.WorldPosition );
		}
		_compiled.Work( _playerPositions, WorkBudgetMs );
	}

	/// <summary>
	/// Scripts are compiled the first time each method runs, which made the first hole hitch for most of a
	/// second. So while the map's loading in, punch a bullet hole and blow a crater into a box of our own far
	/// below the map, then throw it away. Once is enough: on the next map the scripts are still compiled.
	/// </summary>
	void WarmUp()
	{
		try
		{
			MakeRocks();
			EarthMaterial();
		}
		catch ( Exception e )
		{
			Log.Warning( $"WorldDestruction: making rubble failed: {e.Message}" );
		}
		if ( _warmUps.Count > 0 ) return;
		_warmUps.Add( true );

		GameObject scratch = null;
		MeshComponent mc = null;
		_warming = true;
		try
		{
			scratch = new GameObject( true, "destruction warm-up" );
			scratch.Flags |= GameObjectFlags.NotSaved;
			scratch.NetworkMode = NetworkMode.Never;
			scratch.Tags.Add( "world" );
			scratch.WorldPosition = new Vector3( 0, 0, -60000f );

			mc = scratch.AddComponent<MeshComponent>( false );
			mc.Collision = MeshComponent.CollisionType.Mesh;
			mc.Mesh = BoxMesh( 32f );
			mc.Enabled = true;

			var top = scratch.WorldPosition + Vector3.Up * 32f;
			PunchHole( HoleVolume( top, ChipRadius, Vector3.Up, ChipDepth, 1 ), top, ChipRadius, Vector3.Up );
			var beside = top + Vector3.Forward * 16f;
			PunchHole( HoleVolume( beside, PunctureRadius, Vector3.Up, -70f, 2 ), beside, PunctureRadius, Vector3.Up );
			StartBlast( 0, top + Vector3.Left * 16f, 30f, Vector3.Up, 10f, KindBlast, 3, false );
			while ( _blastOpen ) BlastNext();
			StartBlast( 0, top + Vector3.Left * 8f, 16f, Vector3.Up, -64f, KindDeeper, 4, false );
			while ( _blastOpen ) BlastNext();
			DropPiece( top + Vector3.Right * 20f, Vector3.Up, 12f, 64f, "-4,-4;4,-4;4,4;-4,4" );
			PrepareLaser( LaserOutline( top + new Vector3( -20f, 20f, 8f ), top + new Vector3( -20f, 20f, -70f ), top + new Vector3( -10f, 21f, 8f ), top + new Vector3( -10f, 21f, -70f ) ), LaserWidth, true, FrameBudgetMs );
			CutLaser();
			MeasureThickness( top + Vector3.Right * 16f, Vector3.Up );
		}
		catch ( Exception e )
		{
			Log.Warning( $"WorldDestruction: warm-up failed: {e.Message}" );
		}
		_parts.Clear();
		_carveVolume = null;
		_blastOpen = false;
		_dirty.Clear();
		_blastDepth = 0f;
		_warming = false;

		if ( mc is not null )
		{
			_originals.Remove( mc );
			_index.Forget( mc.Mesh );
		}
		if ( scratch.IsValid() ) scratch.Destroy();
	}

	bool _warming;
	/// <summary>Has something in it once the scripts have been warmed up. (Empty again after a hotload, which is right.)</summary>
	static readonly List<bool> _warmUps = new();

	/// <summary>
	/// A closed box, for the warm-up.
	/// </summary>
	static PolygonMesh BoxMesh( float s )
	{
		var mesh = new PolygonMesh();
		var h = mesh.AddVertices( new Vector3[]
		{
			new Vector3( -s, -s, -s ), new Vector3( s, -s, -s ), new Vector3( s, s, -s ), new Vector3( -s, s, -s ),
			new Vector3( -s, -s, s ), new Vector3( s, -s, s ), new Vector3( s, s, s ), new Vector3( -s, s, s ),
		} );
		mesh.AddFace( h[0], h[3], h[2], h[1] );
		mesh.AddFace( h[4], h[5], h[6], h[7] );
		mesh.AddFace( h[0], h[1], h[5], h[4] );
		mesh.AddFace( h[2], h[3], h[7], h[6] );
		mesh.AddFace( h[1], h[2], h[6], h[5] );
		mesh.AddFace( h[3], h[0], h[4], h[7] );
		return mesh;
	}

	//
	// Blasts
	//
	// Things don't break in neat bowls. A wall loses a shallow layer around the hole, the hole itself is angular, and
	// lumps come off its edge. So a blast takes out several rough convex chunks, one after another; each is cut and
	// lined on its own, which also cuts the linings of the ones before it. Soil has no edges to break: it gets a wide,
	// shallow bowl and a lump or two.
	//
	// It's all spread over frames, a step at a time (see BlastNext): a chunk is cut out of one mesh after another,
	// then lined, and when the last chunk's out the meshes are rebuilt. Nothing shows until then.
	//

	// The chunks still to take out of the blast being made: their corners
	readonly List<Vector3[]> _parts = new();
	/// <summary>Is a blast being made? From its first chunk until its meshes are rebuilt.</summary>
	bool _blastOpen;
	int _blastId;
	Vector3 _blastPosition;
	Vector3 _blastNormal;
	float _blastRadius;
	float _blastDepth;
	bool _blastSoil;
	float _blastMs;
	float _blastWorst;
	int _blastFaces;
	float _blastRim;
	Material _blastMaterial;

	/// <summary>
	/// How far from its position a blast can cut.
	/// </summary>
	static float BlastReach( float radius, float depth ) => MathF.Max( radius * 1.5f, MathF.Abs( depth ) + radius * 0.5f ) + 4f;

	void StartBlast( int id, Vector3 position, float radius, Vector3 normal, float depth, int kind, int seed, bool simple )
	{
		var soil = kind == KindSoil;
		var breach = kind == KindBreach;
		_blastId = id;
		_blastPosition = position;
		_blastNormal = normal;
		_blastRadius = radius;
		_blastDepth = depth;
		_blastSoil = soil;
		_blastMs = 0f;
		_blastWorst = 0f;
		_blastFaces = 0;
		_blastRim = 0f;
		_blastMaterial = null;
		_parts.Clear();
		_carveVolume = null;
		_blastOpen = true;

		var rng = new Random( seed );
		var through = depth < 0f;
		var deep = MathF.Abs( depth );
		var u = FrameU( normal );
		var v = DestructionMath.Cross( normal, u );

		// The layer that comes off around it
		if ( kind == KindBlast && radius >= 28f && !simple )
			AddPart( rng, position, u, v, normal, radius * 1.12f, MathF.Min( radius * (0.05f + rng.NextSingle() * 0.05f), deep * 0.35f ), false, 7, 0.24f );

		// The hole itself
		if ( breach ) AddBreach( rng, position, u, v, normal, radius, deep );
		else AddPart( rng, position, u, v, normal, radius * (soil ? 0.98f : through ? 0.82f : 0.9f), deep, through, soil ? 9 : 7, soil ? 0.08f : 0.2f );

		// Lumps off its edge
		var lumps = simple || kind == KindDeeper || radius < 14f ? 1 : soil || radius < 40f ? 2 : 3;
		SpawnDust( position + normal * radius * 0.3f, normal, radius );

		var turn = rng.NextSingle() * DestructionMath.Tau;
		for ( int i = 0; i < lumps; i++ )
		{
			var angle = turn + (i + rng.NextSingle() * 0.6f) * DestructionMath.Tau / lumps;
			var out1 = u * MathF.Cos( angle ) + v * MathF.Sin( angle );
			var size = radius * ((through ? 0.26f : 0.32f) + rng.NextSingle() * 0.2f);
			var at = position + out1 * radius * ((through ? 0.7f : 0.58f) + rng.NextSingle() * 0.2f);
			var goes = through && rng.NextSingle() < 0.6f;
			var lumpDepth = goes ? deep : MathF.Min( deep * (0.3f + rng.NextSingle() * 0.35f), size );
			// (Nothing out of the floor something's about to drive over)
			if ( breach && at.z - size * 1.3f < _breachFloor ) continue;
			AddPart( rng, at, u, v, normal, size, lumpDepth, goes, 5, 0.25f );
		}
		if ( !breach ) return;

		// The way through is made now, all of it: what's coming is nearly here
		var points = _parts[0];
		_parts.RemoveAt( 0 );
		var shape = DestructionTopology.Hull( points );
		if ( shape is not null )
		{
			Carve( DestructionVolume.Create( points, shape ), radius, Shades[1] );
			_blastFaces += _liningFaces;
			_blastRim = _rimAway.Length;
			_blastMaterial = _rimMaterial;
			FinishCut();
			// It bursts out of the far side
			SpawnDust( position - normal * (deep + 4f), -normal, radius );
			SpawnDebris( position - normal * (deep + 4f), -normal, _rimMaterial, 10, 3.5f, 380f );
		}
		else Log.Warning( $"WorldDestruction: no shape for the hole of blast {id}" );
		CarryThrough( id );
	}

	const float NoFloor = -1.0e30f;
	/// <summary>
	/// The height of the floor in front of the wall something's going through, or NoFloor, the height behind it, and
	/// how far past the wall the hole goes on.
	/// </summary>
	float _breachFloor = NoFloor;
	float _breachFloorBehind = NoFloor;
	float _breachPast;

	/// <summary>
	/// The hole something goes through: nearly round, as wide at the back as at the front, and flat along the floor.
	/// </summary>
	void AddBreach( Random rng, Vector3 position, Vector3 u, Vector3 v, Vector3 n, float radius, float depth )
	{
		var points = new List<Vector3>();
		var turn = rng.NextSingle() * DestructionMath.Tau;
		var proud = MathF.Max( 1f, radius * 0.06f );
		AddRing( points, rng, position, u, v, n, turn, radius, 0.06f, 10, proud, proud * 0.6f );
		AddRing( points, rng, position, u, v, n, turn + 0.3f, radius * 0.98f, 0.06f, 9, -depth - _breachPast - proud * 1.6f, proud * 0.6f );
		// Flat along the floor at the front, and along the floor behind at the back. (Not quite level: a flat side with
		// more than three corners would confuse the hull.)
		for ( int i = 0; i < points.Count; i++ )
		{
			var floor = i < 10 ? _breachFloor : _breachFloorBehind;
			if ( points[i].z < floor ) points[i] = points[i].WithZ( floor + i * 0.06f );
		}
		_parts.Add( points.ToArray() );
	}

	/// <summary>
	/// A rough chunk to take out: an uneven ring of corners just in front of the surface, narrowing to a few at the
	/// bottom, or carrying on out of the other side. No two corners at quite the same height: a flat side with more
	/// than three corners would confuse the hull.
	/// </summary>
	void AddPart( Random rng, Vector3 position, Vector3 u, Vector3 v, Vector3 n, float radius, float depth, bool through, int corners, float rough )
	{
		var points = new List<Vector3>();
		var turn = rng.NextSingle() * DestructionMath.Tau;
		var proud = MathF.Max( 1f, radius * 0.06f );
		AddRing( points, rng, position, u, v, n, turn, radius, rough, corners, proud, proud * 0.6f );
		if ( through )
		{
			AddRing( points, rng, position, u, v, n, turn + 0.4f, radius * 0.92f, rough, corners - 1, -depth - proud * 1.6f, proud * 0.6f );
		}
		else
		{
			AddRing( points, rng, position, u, v, n, turn + 0.4f, radius * 0.72f, rough, corners - 2, -depth * 0.62f, depth * 0.12f );
			AddRing( points, rng, position, u, v, n, turn + 1f, radius * 0.34f, rough, 3, -depth, depth * 0.1f );
		}
		_parts.Add( points.ToArray() );
	}

	static void AddRing( List<Vector3> points, Random rng, Vector3 position, Vector3 u, Vector3 v, Vector3 n, float turn, float radius, float rough, int corners, float height, float uneven )
	{
		for ( int i = 0; i < corners; i++ )
		{
			var angle = turn + (i + (rng.NextSingle() - 0.5f) * 0.6f) * DestructionMath.Tau / corners;
			var r = radius * (1f + (rng.NextSingle() * 2f - 1f) * rough);
			points.Add( position + (u * MathF.Cos( angle ) + v * MathF.Sin( angle )) * r + n * (height + rng.NextSingle() * uneven) );
		}
	}

	/// <summary>
	/// The next step of the blast being made: start on its next chunk, cut that out of one more mesh or line it, or,
	/// once they're all out, rebuild what changed. Small steps, so that a frame can stop after any of them.
	/// </summary>
	void BlastNext()
	{
		RealTimeSince timer = 0;
		var finished = false;
		try
		{
			if ( _carveVolume is not null )
			{
				if ( CarveStep() )
				{
					_blastFaces += _liningFaces;
					if ( _rimMaterial is not null && _rimAway.Length > _blastRim )
					{
						_blastRim = _rimAway.Length;
						_blastMaterial = _rimMaterial;
					}
				}
			}
			else if ( _parts.Count > 0 )
			{
				var points = _parts[0];
				_parts.RemoveAt( 0 );
				var shape = DestructionTopology.Hull( points );
				_liningFaces = 0;
				if ( shape is not null ) CarveBegin( DestructionVolume.Create( points, shape ), _blastRadius, _blastSoil ? SoilShade : Shades[1] );
			}
			else
			{
				_blastOpen = false;
				finished = true;
				FinishBlast();
			}
		}
		catch ( Exception e )
		{
			Log.Warning( $"WorldDestruction: blast {_blastId} failed: {e.Message}" );
			_carveVolume = null;
		}
		_blastMs += timer * 1000f;
		_blastWorst = MathF.Max( _blastWorst, timer * 1000f );
		if ( finished ) LastTimings = $"blast r={_blastRadius:0} depth {_blastDepth:0}: {_blastMs:0.0}ms, longest part {_blastWorst:0.0}ms, lining {_blastFaces} faces";
	}

	void FinishBlast()
	{
		var touched = _dirty.Count;
		FinishCut();
		if ( touched == 0 || _warming ) return;

		if ( _blastDepth > 0f ) LightCrater( _blastPosition, _blastNormal, _blastRadius );
		WakePhysics( _blastPosition, _blastRadius * 2f );
		var radius = _blastRadius;
		SpawnDebris( _blastPosition + _blastNormal * radius * 0.3f, _blastNormal, _blastMaterial, (int)(MathX.Remap( radius, 8f, 64f, 5f, 18f ) * (IsBehind ? 0.3f : 1f)), MathX.Remap( radius, 8f, 64f, 2f, 5.5f ), MathX.Remap( radius, 8f, 64f, 150f, 420f ), _blastSoil );
		Log.Info( $"WorldDestruction: blast {_blastId} at {_blastPosition} r={radius:0} {(_blastDepth < 0f ? $"through {-_blastDepth:0}" : $"{_blastDepth:0} deep")}, facing {_blastNormal}: cut {touched} meshes, lining {_blastFaces} faces" );
	}

	/// <summary>The meshes that have been cut, but not rebuilt yet.</summary>
	readonly HashSet<MeshComponent> _dirty = new();

	void FinishCut()
	{
		foreach ( var mc in _dirty )
			if ( mc.IsValid() ) Refresh( mc );
		_dirty.Clear();
	}

	static bool IsMapMesh( MeshComponent mc ) => mc.IsValid() && mc.Enabled && mc.Mesh is not null && mc.Tags.Has( "world" ) && !mc.Tags.Has( DestructionCompiledMap.Fallen );
	//
	// Bullet holes
	//
	// Each bullet makes its own small hole: an octagon a few units across, as a shallow cone-shaped pit in
// anything solid or a straight tube through something thin. More hits on the same spot dig it deeper, until it
// goes through. It's cut and lined like everything else (see Carving below).
//
// It's plain arithmetic on identical meshes, so every machine makes the same hole, and it goes into the map mesh
// itself, so players who join later get it too.
//

	/// <summary>Metal, wood, plastic and glass: a small clean puncture.</summary>
	public const float PunctureRadius = 2.2f;
	/// <summary>A puncture into something too thick to go through only dents it this deep.</summary>
	public const float PunctureDepth = 1.2f;
	/// <summary>A puncture goes through anything up to this thick.</summary>
	public const float PunctureThrough = 8f;
	/// <summary>Concrete, brick and the rest: a wider, shallow chip.</summary>
	public const float ChipRadius = 3.5f;
	public const float ChipDepth = 2f;
	/// <summary>Each further hit on a chip digs it this much deeper, and a little wider, up to this.</summary>
	public const float ChipDeepening = 3f;
	public const float MaxChipRadius = 6f;
	/// <summary>The deepest a pit gets in something too thick to go through.</summary>
	public const float MaxPitDepth = 9f;

	/// <summary>
	/// Bullets go straight through concrete and the like up to this thick, and dig through up to
	/// <see cref="DigThrough"/> with a few hits on the same spot: about four, however thick.
	/// </summary>
	public const float ShootThrough = 6f;
	public const float DigThrough = 64f;
	public const float Solid = 10000f;

	const float CellSize = 16f;
	const int HoleSides = 8;

	/// <summary>
	/// Each hole rebuilds a mesh on every machine, so automatic fire is capped.
	/// </summary>
	const int MaxHolesPerSecond = 20;

	/// <summary>
	/// Safety valve: how many faces bullet holes may add to one mesh.
	/// </summary>
	const int HoleFaceBudget = 4000;
	readonly Dictionary<MeshComponent, int> _baseFaces = new();
	int _holesThisSecond;
	RealTimeSince _holeSecond;
	readonly List<Vector3> _recentHoles = new();

	// Host: the holes made so far, as parallel lists (scripts can't keep lists of their own types). A bullet
	// landing in one hits its lining, not the surface; it deepens a pit, and passes through a hole that
	// already goes through.
	readonly List<Vector3> _holePosition = new();
	readonly List<Vector3> _holeNormal = new();
	readonly List<float> _holeRadius = new();
	readonly List<float> _holeDepth = new();
	readonly List<float> _holeThickness = new();
	readonly List<int> _holeSeed = new();
	const int MaxTrackedHoles = 1024;

	// The decals there were last frame, and the ones that are new since
	readonly HashSet<Decal> _decals = new();
	readonly HashSet<Decal> _newDecals = new();

	// Weapons have no event for hitting the world, but every hit leaves the surface's bullet mark - a decal -
	// parented to what it hit. The host sees everyone's shots that way, so it looks for new decals on the map.
	// Which ones are new is left to the sets: going through everything on the map here every frame cost most of a
	// millisecond with nothing happening.
	void WatchBulletImpacts()
	{
		if ( _holeSecond > 1f ) { _holeSecond = 0; _holesThisSecond = 0; }

		_newDecals.Clear();
		_newDecals.UnionWith( Scene.GetAllComponents<Decal>() );
		var count = _newDecals.Count;
		_newDecals.ExceptWith( _decals );
		if ( _newDecals.Count == 0 && count == _decals.Count ) return;

		// (Still seen while it's off, so turning it on doesn't count old hits)
		if ( _enabled )
		{
			foreach ( var decal in _newDecals ) OnDecal( decal.GameObject );
		}
		_decals.Clear();
		_decals.UnionWith( Scene.GetAllComponents<Decal>() );
	}

	/// <summary>
	/// Host: make holes for what the watcher found.
	/// </summary>
	void WatchWeapons()
	{
		_watcher.Update();
		for ( int i = 0; i < _watcher.Blasts.Count; i++ ) RequestBlast( _watcher.Blasts[i], _watcher.BlastSizes[i] );
		for ( int i = 0; i < _watcher.Shots.Count; i++ ) RequestBulletHole( _watcher.Shots[i], _watcher.ShotNormals[i], _watcher.ShotMarks[i] );
	}

	/// <summary>
	/// Half-Life's marks aren't on what they hit, but loose at the top of the scene: "{shot1 decal" and so on.
	/// </summary>
	bool OnLooseMark( GameObject mark )
	{
		if ( !mark.Name.EndsWith( " decal" ) || !(mark.Name.Contains( "shot" ) || mark.Name.Contains( "bullet" ) || mark.Name.Contains( "break" )) ) return false;
		var into = mark.WorldRotation.Forward;
		var tr = TraceMap( mark.WorldPosition - into * 3f, mark.WorldPosition + into * 6f );
		if ( !tr.Hit ) return true;
		_watcher.NoteMark( mark.WorldPosition );
		RequestBulletHole( tr.HitPosition, tr.Normal, tr.Surface?.ResourceName ?? "" );
		return true;
	}

	void OnDecal( GameObject mark )
	{
		if ( !mark.IsValid() ) return;
		if ( OnLooseMark( mark ) ) return;

		// (The decal can be on a child of the mark)
		if ( !IsBulletMark( mark ) )
		{
			mark = mark.Parent;
			if ( !mark.IsValid() || !mark.Name.EndsWith( "bullet-decal" ) ) return;
		}

		var on = mark.Parent;
		if ( !on.IsValid() || !on.Tags.Has( "world" ) || on.Tags.Has( DestructionCompiledMap.Fallen ) ) return;
		var mc = on.GetComponent<MeshComponent>();
		if ( !(mc.IsValid() && !mc.HideInGame) && !_compiled.IsWhole( on ) ) return;

		// The decal faces into the surface
		_watcher.NoteMark( mark.WorldPosition );
		RequestBulletHole( mark.WorldPosition, -mark.WorldRotation.Forward, mark.Name );
	}

	/// <summary>
	/// Is this the mark a bullet leaves? The sandbox's own are called "metal_bullet-decal" and so on. Maps from a
	/// mounted game have their own ("gmod_impact.concrete"), so ask the surface it's on what its mark is.
	/// </summary>
	bool IsBulletMark( GameObject go )
	{
		if ( go.Name.EndsWith( "bullet-decal" ) ) return true;
		var into = go.WorldRotation.Forward;
		var tr = TraceMap( go.WorldPosition - into * 3f, go.WorldPosition + into * 6f );
		return tr.Hit && tr.Surface?.PrefabCollection.BulletImpactDecal?.Name == go.Name;
	}

	/// <summary>
	/// Host: a bullet hit the map here. Work out the hole and send it to everyone.
	/// </summary>
	public void RequestBulletHole( Vector3 position, Vector3 normal, string mark )
	{
		if ( _holesThisSecond >= MaxHolesPerSecond ) return;
		foreach ( var recent in _recentHoles )
			if ( (recent - position).Length < 0.5f ) return;

		normal = normal.Normal;
		var thin = mark.Contains( "metal" ) || mark.Contains( "wood" ) || mark.Contains( "plastic" ) || mark.Contains( "glass" );

		// Inside a hole already made?
		for ( int i = _holePosition.Count - 1; i >= 0; i-- )
		{
			var offset = position - _holePosition[i];
			var along = DestructionMath.Dot( offset, _holeNormal[i] );
			var across = (offset - _holeNormal[i] * along).Length;
			// Impact decals can sit a couple of units off the surface, hence the room in front. A hit just
			// beside a chip still counts towards it, so sustained fire chews one hole rather than many.
			if ( across > _holeRadius[i] * 1.4f || along > 3f || along < -MathF.Abs( _holeDepth[i] ) - 1.5f ) continue;

			// Through already: the bullet went through. A pit: dig it deeper and a little wider, and through
			// once it reaches the back. (Same centre and shape, so the bigger hole always covers the old one.)
			if ( _holeDepth[i] < 0f ) return;

			// Pits stop at a sensible depth in the ground, or anything else too thick, and only widen after that
			var deeper = _holeDepth[i] + DigStep( _holeThickness[i], thin ? PunctureDepth : ChipDeepening );
			var wider = MathF.Min( _holeRadius[i] + 0.5f, thin ? PunctureRadius * 1.5f : MaxChipRadius );
			if ( deeper >= _holeThickness[i] ) deeper = -_holeThickness[i];
			else if ( _holeThickness[i] > DigThrough && deeper > MaxPitDepth )
			{
				// (Always a little deeper, so none of the old pit is left sticking out of the new one)
				if ( wider == _holeRadius[i] ) return;
				deeper = MathF.Max( MaxPitDepth, _holeDepth[i] + 0.25f );
			}
			_holeDepth[i] = deeper;
			_holeRadius[i] = wider;

			_holesThisSecond++;
			Send( KindHole, _nextId++, DestructionMath.V4( _holePosition[i], _holeRadius[i] ), DestructionMath.V4( _holeNormal[i], _holeDepth[i] ), _holeSeed[i], "" );
			if ( _holeDepth[i] < 0f ) CheckLoose( _holePosition[i], 24f );
			return;
		}

		// Impact decals sit a little off the surface. Put the hole on the surface itself, or its rim and lining
		// end up floating in front of the wall.
		var hit = TraceMap( position + normal * 3f, position - normal * 6f );
		var target = hit.Hit ? hit.GameObject?.GetComponent<MeshComponent>() : null;
		var whole = hit.Hit && _compiled.IsWhole( hit.GameObject );
		if ( !whole && (!target.IsValid() || target.Mesh is null) ) return;
		position = hit.HitPosition;
		normal = hit.Normal;

		// (A compiled map's own collision hasn't any holes in it yet, and becomes a piece when this one's made.)
		if ( !whole )
		{
			var faces = CountFaces( target.Mesh );
			if ( !_baseFaces.ContainsKey( target ) ) _baseFaces[target] = faces;
			if ( faces > _baseFaces[target] + HoleFaceBudget ) return;
		}

		var thickness = MeasureThickness( position, normal );

		// A negative depth means "through something this thick"
		var radius = thin ? PunctureRadius : ChipRadius;
		var depth = thin ? PunctureDepth : MathF.Min( ChipDepth, thickness * 0.5f );
		if ( thickness <= (thin ? PunctureThrough : ShootThrough) ) depth = -thickness;
		else if ( thickness <= DigThrough ) depth = DigStep( thickness, depth );

		_holesThisSecond++;
		_recentHoles.Add( position );
		if ( _recentHoles.Count > 32 ) _recentHoles.RemoveAt( 0 );

		var seed = Game.Random.Int( 1, 2147483646 );
		if ( _holePosition.Count >= MaxTrackedHoles )
		{
			_holePosition.RemoveAt( 0 ); _holeNormal.RemoveAt( 0 ); _holeRadius.RemoveAt( 0 );
			_holeDepth.RemoveAt( 0 ); _holeThickness.RemoveAt( 0 ); _holeSeed.RemoveAt( 0 );
		}
		_holePosition.Add( position );
		_holeNormal.Add( normal );
		_holeRadius.Add( radius );
		_holeDepth.Add( depth );
		_holeThickness.Add( thickness );
		_holeSeed.Add( seed );

		Send( KindHole, _nextId++, DestructionMath.V4( position, radius ), DestructionMath.V4( normal, depth ), seed, "" );
	}

	/// <summary>
	/// How much deeper each hit digs into something this thick.
	/// </summary>
	static float DigStep( float thickness, float ground ) => thickness > DigThrough ? ground : MathF.Max( ground, thickness * 0.26f );

	/// <summary>
	/// Host: how far it is through what was hit to the other side, or <see cref="Solid"/> if that's a long way or
	/// there isn't one: the ground, or a wall with nothing behind it. Traces only hit the front of faces, so the far
	/// side is found by tracing back towards the surface from further and further behind it.
	/// </summary>
	float MeasureThickness( Vector3 position, Vector3 normal )
	{
		foreach ( var reach in new float[] { 5f, 9f, 13f, 18f, 26f, 34f, 50f, DigThrough + 2f } )
		{
			var tr = TraceMap( position - normal * reach, position - normal * 0.5f );
			if ( !tr.Hit || tr.StartedSolid ) continue;
			// Side on, or a solid block's side that's never seen, with nothing past it
			if ( DestructionMath.Dot( tr.Normal, normal ) > -0.3f ) continue;
			if ( !IsWayOut( tr ) ) continue;
			return MathF.Max( reach - tr.Distance, 1f );
		}
		return Solid;
	}

	/// <summary>
	/// Is what a trace hit from behind really the other side of something? Not if it's never seen, or has something else
	/// solid right up against it.
	/// </summary>
	bool IsWayOut( SceneTraceResult tr )
	{
		var mc = tr.GameObject?.GetComponent<MeshComponent>();
		if ( !IsMapMesh( mc ) && !_compiled.IsDrawn( tr.HitPosition, tr.Normal ) ) return false;
		return !_compiled.IsInBlock( tr.HitPosition + tr.Normal * 0.5f ) || (IsMapMesh( mc ) && !IsOriginalFace( mc, tr.HitPosition, tr.Normal ));
	}

	/// <summary>
	/// A bullet hole's volume. <paramref name="depth"/> is how deep a pit to make, or when negative, the thickness
	/// of what to go through. It starts a little in front of the surface, and a tube ends a little past the other
	/// side, so both are cut even where they're not quite flat.
	/// </summary>
	DestructionVolume HoleVolume( Vector3 position, float radius, Vector3 normal, float depth, int seed )
	{
		var through = depth < 0f;
		depth = MathF.Abs( depth );
		var n = normal.Normal;
		var u = FrameU( n );
		var v = DestructionMath.Cross( n, u );

		// A slightly squashed octagon, turned at random
		var rng = new Random( seed );
		var spin = rng.NextSingle() * DestructionMath.Tau;
		var stretch = 0.85f + rng.NextSingle() * 0.3f;

		// The front ring; a pit's sides slope, so it's wider there than at the surface
		const float proud = 0.5f;
		var wider = through ? 1f : 1f + 0.45f * proud / (0.75f * depth);
		var points = new Vector3[through ? HoleSides * 2 : HoleSides * 2 + 1];
		for ( int i = 0; i < HoleSides; i++ )
		{
			var a = spin + DestructionMath.Tau * i / HoleSides;
			// (Uneven, but not so much that it isn't convex any more)
			var jag = 0.86f + 0.28f * rng.NextSingle();
			var arm = (u * (MathF.Cos( a ) * stretch) + v * (MathF.Sin( a ) / stretch)) * radius * jag;
			points[i] = position + arm * wider + n * proud;
			points[HoleSides + i] = through ? position + arm - n * (depth + 1f) : position + arm * 0.55f - n * depth * 0.75f;
		}
		// The tip's a bit off centre: a shot along the middle, right at the point where all its faces meet, can slip
		// between them. (By the same amount however wide the pit is, so a bigger one holds all of a smaller one.)
		if ( !through )
		{
			var a = spin + DestructionMath.Pi / HoleSides;
			points[HoleSides * 2] = position - n * depth + (u * MathF.Cos( a ) + v * MathF.Sin( a )) * 0.3f;
		}

		if ( through ) _tube ??= DestructionTopology.Hole( true, points, HoleSides );
		else _pit ??= DestructionTopology.Hole( false, points, HoleSides );
		return DestructionVolume.Create( points, through ? _tube : _pit );
	}

	DestructionTopology _tube;
	DestructionTopology _pit;

	void PunchHole( DestructionVolume volume, Vector3 position, float radius, Vector3 normal )
	{
		RealTimeSince timer = 0;
		var touched = Carve( volume, radius, Shades[0] );
		FinishCut();
		var carvedMs = timer * 1000f;
		if ( touched.Count > 0 )
		{
			WakePhysics( position, volume.Outer * 2f );
			// Chips knock out a few crumbs; punctures through metal and the like don't
			// (These touch nothing, and are gone in a moment: they fly back the way the next bullet comes, and one
			// lying in the pit would stop it too)
			if ( radius >= ChipRadius ) SpawnDebris( position + normal * 1.5f, normal, _rimMaterial, Game.Random.Int( 1, 3 ), 1.2f, 120f, false, true );
		}
		LastTimings = $"bullet hole r={radius:0.0}: {_carveTimings}, effects {timer * 1000f - carvedMs:0.0}ms ({touched.Count} meshes, lining {_liningFaces} faces)";
	}

	//
	// Laser cuts. As a beam sweeps along it takes out a thin slab of everything it goes through. A slab only covers the
	// part of the beam that has any map in it: one for each wall, usually.
	//

	/// <summary>How wide a laser cuts.</summary>
	public const float LaserWidth = 1.6f;
	/// <summary>It goes this far into something that has no other side: the ground.</summary>
	const float LaserSink = 64f;
	const float LaserMargin = 3f;
	const int MostLaserCuts = 1000;

	// Host: the cuts made so far, for the search for loose pieces, which can't see anything that thin by itself: in
	// fours, the beam's start and end before and after
	readonly List<Vector3> _laserCuts = new();
	// What was cut since the last search: points on both sides of the cut, and which way the beam went
	List<Vector3> _laserSeeds = new();
	Vector3 _laserWay;
	RealTimeSince _laserLast;
	RealTimeSince _laserFirst;

	/// <summary>
	/// Cut through everything between where a laser's beam was and where it is now. Host only, and does nothing while
	/// world destruction is off.
	/// </summary>
	public static void RequestLaser( Vector3 a0, Vector3 a1, Vector3 b0, Vector3 b1 )
	{
		if ( !Networking.IsHost ) return;
		var system = GetCurrent();
		if ( system is null || !system._enabled ) return;
		system.SendLaser( a0, a1, b0, b1 );
	}

	void SendLaser( Vector3 a0, Vector3 a1, Vector3 b0, Vector3 b1 )
	{
		var length = MathF.Min( (a0 - a1).Length, (b0 - b1).Length );
		if ( length < 1f || (a1 - b1).Length < 0.1f ) return;

		// Where the map is along the beam, from a row of rays between the two: from, to, and whether it's
		// out in the open there
		var spans = new List<Vector3>();
		var hits = new List<Vector3>();
		var rays = Math.Clamp( (int)((a1 - b1).Length / 6f), 2, 24 );
		for ( int i = 0; i <= rays; i++ )
		{
			var before = spans.Count;
			var hitsBefore = hits.Count;

			// A ray right along the side of an older cut can miss where it comes out. If it does come out just beside it,
			// that's what counts.
			var beside = 1f / (a1 - b1).Length;
			for ( int attempt = 0; attempt < 3; attempt++ )
			{
				var t = i / (float)rays + (attempt == 0 ? 0f : attempt == 1 ? beside : -beside);
				var from = a0 + (b0 - a0) * t;
				var found = new List<Vector3>();
				var at = new List<Vector3>();
				FindSpans( from, (a1 + (b1 - a1) * t - from).Normal, length, found, at );
				var comesOut = AllOpen( found );
				if ( attempt > 0 && !comesOut ) continue;
				if ( attempt > 0 )
				{
					spans.RemoveRange( before, spans.Count - before );
					hits.RemoveRange( hitsBefore, hits.Count - hitsBefore );
				}
				spans.AddRange( found );
				if ( i == rays / 2 ) hits.AddRange( at );
				if ( comesOut ) break;
			}
		}
		if ( spans.Count == 0 ) return;
		SortSpans( spans );

		var wayA = (a1 - a0).Normal;
		var wayB = (b1 - b0).Normal;
		for ( int i = 0; i < spans.Count; i++ )
		{
			var near = spans[i].x;
			var far = spans[i].y;
			var comesOut = spans[i].z > 0f;
			while ( i + 1 < spans.Count && spans[i + 1].x <= far + 1f )
			{
				i++;
				// (Some of the beam can come out while the rest doesn't. Then it's lined: better that than a gap.)
				comesOut &= spans[i].z > 0f;
				far = MathF.Max( far, spans[i].y );
			}
			near = MathF.Max( near, 0f );
			if ( far > length )
			{
				far = length;
				comesOut = false;
			}
			// (Never quite as deep as the last one either)
			if ( !comesOut ) far -= Game.Random.Float( 0f, 4f ) + (_nextId % 2) * 5f;
			if ( far - near < 0.5f ) continue;

			var p0 = a0 + wayA * near;
			var p1 = a0 + wayA * far;
			var q0 = b0 + wayB * near;
			var q1 = b0 + wayB * far;
			// (Never quite as wide as the last one: two sides in the same place would be hard to tell apart)
			var width = LaserWidth * (_nextId % 2 == 0 ? 1f : 1.15f) * (1f + Game.Random.Float( 0f, 0.1f ));
			Send( KindLaser, _nextId++, DestructionMath.V4( (p0 + p1 + q0 + q1) * 0.25f, width ), new Vector4( 0f, 0f, 0f, comesOut ? 1f : 0f ), 0, LaserOutline( p0, p1, q0, q1 ) );

			// (Where it ends inside something, both sides are still connected there)
			if ( !comesOut )
			{
				p1 -= wayA * 10f;
				q1 -= wayB * 10f;
			}
			_laserCuts.Add( p0 ); _laserCuts.Add( p1 ); _laserCuts.Add( q0 ); _laserCuts.Add( q1 );
		}
		if ( _laserCuts.Count > MostLaserCuts * 4 ) _laserCuts.RemoveRange( 0, _laserCuts.Count - MostLaserCuts * 4 );

		// Look for loose pieces from both sides of it
		if ( _laserSeeds.Count == 0 )
		{
			_laserFirst = 0;
			_laserWay = Vector3.Zero;
		}
		_laserLast = 0;
		_laserWay += wayA + wayB;
		var side = DestructionMath.Cross( wayA + wayB, b1 - a1 ).Normal * 4f;
		foreach ( var hit in hits )
		{
			_laserSeeds.Add( hit + side );
			_laserSeeds.Add( hit - side );
		}
	}

	static bool AllOpen( List<Vector3> spans )
	{
		foreach ( var span in spans )
			if ( span.z <= 0f ) return false;
		return true;
	}

	// (Lambdas can't be compiled, so the ones that are needed each get a method of their own.)
	static void SortSpans( List<Vector3> spans ) => spans.Sort( ( Vector3 a, Vector3 b ) => a.x.CompareTo( b.x ) );
	static void SortMeshes( List<MeshComponent> meshes ) => meshes.Sort( ( MeshComponent a, MeshComponent b ) => string.CompareOrdinal( MeshKey( a ), MeshKey( b ) ) );
	static void RemoveFaces( PolygonMesh mesh, IEnumerable<int> faces ) => mesh.RemoveFaces( faces.Select( i => mesh.FaceHandleFromIndex( i ) ).ToArray() );

	/// <summary>
	/// Where a beam is in the map: rays there see where it goes in, and back where it comes out. Something it goes into
	/// without coming out again has no other side.
	/// </summary>
	void FindSpans( Vector3 from, Vector3 way, float length, List<Vector3> spans, List<Vector3> hits )
	{
		var goesIn = new List<float>();
		// How far each of those can go on without coming out
		var sinks = new List<float>();
		var comesOut = new List<float>();
		for ( int pass = 0; pass < 2; pass++ )
		{
			var at = 0f;
			for ( int i = 0; i < 96 && at < length; i++ )
			{
				var tr = pass == 0 ? TraceMap( from + way * at, from + way * length ) : TraceMap( from + way * (length - at), from );
				if ( !tr.Hit ) break;
				if ( tr.StartedSolid )
				{
					at += 4f;
					continue;
				}
				at += tr.Distance;
				if ( pass == 0 )
				{
					var mc = tr.GameObject?.GetComponent<MeshComponent>();
					var lining = IsMapMesh( mc ) && !IsOriginalFace( mc, tr.HitPosition, tr.Normal );
					// The end of an older cut isn't a new surface: going on from there would only make it deeper every time.
					// And from one side of an older cut to the other, it goes no deeper than it would have without it.
					if ( !lining || DestructionMath.Dot( tr.Normal, way ) > -0.9f || !HasFace( mc, tr.HitPosition, tr.Normal, true ) )
					{
						var sink = at + LaserSink;
						if ( lining && sinks.Count > 0 && sinks[sinks.Count - 1] > at ) sink = sinks[sinks.Count - 1];
						goesIn.Add( at );
						sinks.Add( sink );
					}
				}
				else if ( IsWayOut( tr ) ) comesOut.Add( length - at );
				at += 0.2f;
			}
		}
		comesOut.Reverse();

		for ( int i = 0; i < goesIn.Count; i++ )
		{
			var x = goesIn[i];
			var next = i + 1 < goesIn.Count ? goesIn[i + 1] : DestructionMath.Huge;
			var end = MathF.Min( sinks[i], next );
			// (Straight on into something else isn't an end)
			var open = end == next ? 1f : 0f;
			foreach ( var y in comesOut )
			{
				if ( y < x || y > next ) continue;
				end = y + LaserMargin;
				open = 1f;
				break;
			}
			spans.Add( new Vector3( x - LaserMargin, end, open ) );
			hits.Add( from + way * x );
		}
		for ( int i = 0; i < comesOut.Count; i++ )
		{
			var y = comesOut[i];
			spans.Add( new Vector3( y - LaserMargin, y + LaserMargin, 1f ) );
			hits.Add( from + way * y );
		}
	}

	static string LaserOutline( Vector3 a0, Vector3 a1, Vector3 b0, Vector3 b1 )
	{
		var numbers = new List<string>();
		foreach ( var p in new Vector3[] { a0, a1, b0, b1 } )
		{
			numbers.Add( Written( p.x ) );
			numbers.Add( Written( p.y ) );
			numbers.Add( Written( p.z ) );
		}
		return string.Join( ",", numbers );
	}

	/// <summary>The next laser cut in the queue, while the map around it's still being made editable.</summary>
	DestructionVolume _laser;

	bool PrepareLaser( string outline, float width, bool comesOut, float budgetMs )
	{
		if ( _laser is null )
		{
			var numbers = DestructionMath.Split( outline, ',' );
			var points = new Vector3[4];
			for ( int i = 0; i < 4; i++ ) points[i] = new Vector3( numbers[i * 3].ToFloat(), numbers[i * 3 + 1].ToFloat(), numbers[i * 3 + 2].ToFloat() );
			_laser = DestructionVolume.Slab( points[0], points[1], points[2], points[3], width, comesOut );
		}
		// (The warm-up only cuts its own box. Asking for the map here would list all of it, on every map, with
		// destruction still off.)
		if ( _warming ) return true;
		foreach ( var centre in _laser.Spheres )
			if ( !_compiled.Prepare( centre, _laser.SphereRadius + 2f, budgetMs ) ) return false;
		return true;
	}

	void CutLaser()
	{
		RealTimeSince timer = 0;
		var volume = _laser;
		_laser = null;
		var touched = Carve( volume, 60f, LaserShade );
		LastTimings = $"laser {volume.Outer * 2f:0}: {timer * 1000f:0.0}ms, {_carveTimings} ({touched.Count} meshes, lining {_liningFaces} faces)";
		if ( touched.Count > 0 && !_warming ) WakePhysics( volume.Centre, volume.Outer );
	}

	/// <summary>
	/// Host: look for loose pieces once the beam has stopped, and now and then while it hasn't.
	/// </summary>
	void CheckLaser()
	{
		if ( _laserSeeds.Count == 0 || (_laserLast < 0.2f && _laserFirst < 1.5f) ) return;

		var box = BBox.FromPoints( _laserSeeds );
		CheckLoose( box.Center, MathF.Max( box.Size.Length * 0.5f, 32f ) );
		// (The newest first: that's where something came loose)
		_laserSeeds.Reverse();
		_checkSeeds[0] = _laserSeeds;
		_checkWay[0] = _laserWay.Normal;
		_laserSeeds = new List<Vector3>();
	}

	//
	// Light in craters. Maps with baked light have none stored under their floors, which were solid when it was
	// baked, so a crater there is pitch black and looks bottomless; on other maps the bottom of one is mostly in its
	// own shadow. A dim light goes in its mouth, just under the floor: that way it reaches the crater but not the
	// floor around it, which faces the other way.
	//

	const int MaxCraterLights = 24;
	readonly List<PointLight> _craterLights = new();

	void LightCrater( Vector3 position, Vector3 normal, float radius )
	{
		if ( normal.z < 0.7f ) return;
		AddCraterLight( position - normal * 2f, radius );
	}

	void AddCraterLight( Vector3 position, float radius )
	{
		// One's enough where craters overlap
		for ( int i = _craterLights.Count - 1; i >= 0; i-- )
		{
			var old = _craterLights[i];
			if ( old.IsValid() && (old.WorldPosition - position).Length > radius * 0.75f && (i > 0 || _craterLights.Count < MaxCraterLights) ) continue;
			if ( old.IsValid() ) old.GameObject.Destroy();
			_craterLights.RemoveAt( i );
		}

		var go = new GameObject( true, "crater light" );
		go.Flags |= GameObjectFlags.NotSaved;
		go.NetworkMode = NetworkMode.Never;
		go.WorldPosition = position;
		var light = go.AddComponent<PointLight>();
		light.LightColor = CraterLight;
		light.Radius = radius * 2.5f;
		light.Shadows = false;
		_craterLights.Add( light );
	}

	static readonly Color CraterLight = new Color( 0.3f, 0.3f, 0.32f );

	void RemoveCraterLights()
	{
		foreach ( var light in _craterLights )
			if ( light.IsValid() ) light.GameObject.Destroy();
		_craterLights.Clear();
	}

	/// <summary>
	/// The light in a crater, for someone who joined after it was made.
	/// </summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	static void SendCraterLight( Vector3 position, float radius ) => GetCurrent()?.AddCraterLight( position, radius );

	static Vector2 To2D( Vector3 p, Vector3 origin, Vector3 u, Vector3 v ) => new Vector2( DestructionMath.Dot( p - origin, u ), DestructionMath.Dot( p - origin, v ) );
	static Vector3 To3D( Vector2 p, Vector3 origin, Vector3 u, Vector3 v ) => origin + u * p.x + v * p.y;

	/// <summary>
	/// The first axis of a plane's coordinates. The second is cross(normal, this), which makes polygons that
	/// face along the normal counter-clockwise.
	/// </summary>
	static Vector3 FrameU( Vector3 n ) => DestructionMath.Cross( n, MathF.Abs( n.z ) < 0.9f ? Vector3.Up : Vector3.Forward ).Normal;

	//
	// Carving
	//
	// Every hole - a bullet's, a blast's, a car's - is a convex volume (DestructionVolume). Each map face it reaches
	// has the volume's cross-section in that face's own plane cut out of it, in 2D (DestructionPolygon), and goes
	// back as convex pieces. That's the same for the surface that was hit, a wall layered behind it, and the lining
	// of an older hole at whatever angle - so holes join where they overlap, and nothing is left poking into a
	// newer hole. The edges that leaves are the hole's rim, which its lining is built from (DestructionLining). The
	// engine's own boolean isn't used: it merges a wall's faces into one big polygon, and gets slower and less
	// reliable with every hole in it.
	//
	// Pieces near a hole are kept to a grid, so a hole only ever touches a few small pieces however many holes
	// are around it.
	//

	// The rim of the hole being made: which of the volume's faces each piece of it is on, and in threes its two ends
	// and the normal of the map face it's in
	readonly List<int> _rimFace = new();
	readonly List<Vector3> _rim = new();

	// How much of it is in each material, and how big those materials' textures are there (repeats per unit)
	readonly Dictionary<Material, float> _rimLength = new();
	readonly Dictionary<Material, Vector2> _rimTexture = new();
	Material _rimMaterial;
	Vector3 _rimAway;
	int _liningFaces;
	string _carveTimings;

	// Where the volume crosses each plane it's been asked about, so a floor made of a lot of faces only needs it
	// worked out once: its frame in threes, and the polygon with the volume's face on each edge
	readonly Dictionary<Vector3, int> _sections = new();
	readonly List<Vector3> _sectionFrames = new();
	readonly List<List<Vector2>> _sectionPolys = new();
	readonly List<List<int>> _sectionTags = new();

	// The carve that's under way. A bullet's is done in one go; a blast's a step at a time.
	DestructionVolume _carveVolume;
	Color32 _carveShade;
	float _carveCell;
	readonly List<MeshComponent> _carveMeshes = new();
	readonly List<MeshComponent> _carveTouched = new();
	readonly List<int> _carveFaces = new();
	int _carveAt;
	MeshComponent _carveTarget;
	float _carveMostRim;
	float _carveCutMs;

	/// <summary>
	/// Cut a volume out of every map mesh it reaches, and line what's left. They're rebuilt by
	/// <see cref="FinishCut"/>. <paramref name="size"/> is
	/// roughly how big it is. Returns the meshes that changed (a list that's used again for the next one).
	/// </summary>
	List<MeshComponent> Carve( DestructionVolume volume, float size, Color32 shade )
	{
		CarveBegin( volume, size, shade );
		while ( !CarveStep() ) { }
		return _carveTouched;
	}

	/// <summary>
	/// Start cutting a volume out of the map: find what it reaches. <see cref="CarveStep"/> does the rest.
	/// </summary>
	void CarveBegin( DestructionVolume volume, float size, Color32 shade )
	{
		_rimFace.Clear(); _rim.Clear(); _rimLength.Clear(); _rimTexture.Clear();
		_sections.Clear(); _sectionFrames.Clear(); _sectionPolys.Clear(); _sectionTags.Clear();
		_rimMaterial = null;
		_rimAway = Vector3.Zero;
		_liningFaces = 0;

		// In the same order on every machine
		var meshes = _carveMeshes;
		meshes.Clear();
		foreach ( var centre in volume.Spheres )
			foreach ( var go in Scene.FindInPhysics( new Sphere( centre, volume.SphereRadius + 0.5f ) ) )
			{
				var mc = go.GetComponent<MeshComponent>();
				if ( IsMapMesh( mc ) && !meshes.Contains( mc ) ) meshes.Add( mc );
			}
		SortMeshes( meshes );

		// Bigger holes keep bigger pieces
		_carveCell = size <= 12f ? CellSize : size <= 40f ? CellSize * 2f : size <= 80f ? CellSize * 4f : CellSize * 8f;
		_carveVolume = volume;
		_carveShade = shade;
		_carveTouched.Clear();
		_carveAt = 0;
		_carveTarget = null;
		_carveMostRim = 0f;
		_carveCutMs = 0f;
	}

	/// <summary>
	/// The next step of the carve that's under way: cut it out of one more mesh, or once that's done for all of
	/// them, line it. True when it's finished.
	/// </summary>
	bool CarveStep()
	{
		RealTimeSince timer = 0;
		var volume = _carveVolume;
		var shade = _carveShade;
		var touched = _carveTouched;
		if ( _carveAt < _carveMeshes.Count )
		{
			var mc = _carveMeshes[_carveAt];
			_carveAt++;
			if ( !IsMapMesh( mc ) ) return false;

			var faces = _carveFaces;
			faces.Clear();
			if ( volume.Spheres.Length == 1 ) _index.Near( mc.Mesh, mc.WorldTransform, volume.Centre, volume.Outer, faces );
			else
			{
				foreach ( var centre in volume.Spheres ) _index.Near( mc.Mesh, mc.WorldTransform, centre, volume.SphereRadius, faces );
				faces = faces.Distinct().ToList();
				faces.Sort();
			}
			if ( faces.Count == 0 ) return false;

			var before = _rimFace.Count;
			var cut = CutMesh( mc, volume, faces, _carveCell );
			_carveCutMs += timer * 1000f;
			if ( !cut ) return false;
			touched.Add( mc );

			// The lining goes in the mesh with the most of its rim
			var length = 0f;
			for ( int i = before; i < _rimFace.Count; i++ ) length += (_rim[i * 3] - _rim[i * 3 + 1]).Length;
			if ( _carveTarget is not null && length <= _carveMostRim ) return false;
			_carveTarget = mc;
			_carveMostRim = length;
			return false;
		}

		_carveVolume = null;
		var target = _carveTarget;
		var cutMs = _carveCutMs;
		if ( _rimFace.Count > 0 )
		{
			var most = 0f;
			foreach ( var entry in _rimLength )
			{
				if ( entry.Value <= most ) continue;
				most = entry.Value;
				_rimMaterial = entry.Key;
			}
			var texture = _rimMaterial is not null && _rimTexture.ContainsKey( _rimMaterial ) ? _rimTexture[_rimMaterial] : new Vector2( 1f / 128f, 1f / 128f );
			// Earth under soil: a crater in it, and any blast with a fair part of its rim in soil or earth - one that
			// digs an older crater deeper, or goes through the ground into a tunnel
			var inSoil = 0f;
			var inAll = 0f;
			foreach ( var entry in _rimLength )
			{
				inAll += entry.Value;
				if ( IsSoilMaterial( entry.Key ) ) inSoil += entry.Value;
			}
			// (Not where the light is in the walls' own materials: there may be none to see the earth by)
			if ( !_compiled.IsBaked( _rimMaterial ) && EarthMaterial() is not null && ((shade.r == SoilShade.r && shade.g == SoilShade.g && shade.b == SoilShade.b) || (shade.r == Shades[1].r && shade.g == Shades[1].g && inSoil > inAll * 0.3f)) )
			{
				_rimMaterial = EarthMaterial();
				texture = new Vector2( EarthRepeats, EarthRepeats );
				shade = SoilShade;
			}
			var lining = DestructionLining.Build( volume, _rimFace, _rim );
			AddLining( target, lining, _rimMaterial, texture, shade );
			if ( _collecting )
			{
				// The other side of what closes the hole closes the piece
				foreach ( var poly in lining )
				{
					var n = DestructionMath.Cross( poly[1] - poly[0], poly[2] - poly[0] );
					var back = new Vector3[poly.Length];
					var coords = new Vector2[poly.Length];
					for ( int k = 0; k < back.Length; k++ )
					{
						back[k] = poly[back.Length - 1 - k];
						coords[k] = LiningTexture( back[k], n, texture );
					}
					Collect( back, coords, _rimMaterial, shade );
				}
			}
		}
		foreach ( var mc in touched ) _dirty.Add( mc );
		_carveTimings = $"cut {cutMs:0.0}ms, lining {timer * 1000f:0.0}ms";
		return true;
	}

	/// <summary>
	/// Cut the volume out of these faces of a mesh. False if none of them reached into it.
	/// </summary>
	bool CutMesh( MeshComponent mc, DestructionVolume volume, List<int> faces, float cell )
	{
		var mesh = mc.Mesh;
		var tx = mc.WorldTransform;
		var same = DestructionMath.IsIdentity( tx );

		// What goes back in: each piece with its plane (origin, u and v, in threes), material and texture mapping
		var pieces = new List<Vector2[]>();
		var frames = new List<Vector3>();
		var materials = new List<Material>();
		var maps = new List<Vector3[]>();
		var shades = new List<Color32>();
		var removed = new List<int>();

		var corners = new List<Vector3>();
		var tris = new List<Vector3>();
		var subjects = new List<Vector2[]>();
		var subjectFrames = new List<Vector3>();
		var subjectMaps = new List<Vector3[]>();
		var holes = new List<Vector2[]>();
		var crossing = new List<int>();

		foreach ( var index in faces )
		{
			if ( !volume.Reaches( _index.Middle( mesh, index ), _index.Radius( mesh, index ) + 0.02f ) ) continue;

			// The engine drops faces it finds degenerate when it tidies a mesh, without saying which, so the
			// index can still list one. A removed face has no edges (and reading its corners would throw).
			var face = mesh.FaceHandleFromIndex( index );
			if ( mesh.GetFaceEdges( face ).Length < 3 )
			{
				_index.Remove( mesh, index );
				continue;
			}

			corners.Clear();
			foreach ( var vert in mesh.GetFaceVertices( face ) ) corners.Add( same ? mesh.GetVertexPosition( vert ) : DestructionMath.ToWorld( tx, mesh.GetVertexPosition( vert ) ) );
			var where = volume.Classify( corners, crossing );
			if ( where < 0 ) continue;

			// Wholly inside: an older lining this hole swallows, say. Just goes.
			if ( where > 0 )
			{
				if ( _collecting ) Collect( corners.ToArray(), mesh.GetFaceTextureCoords( face ), mesh.GetFaceMaterial( face ), ShadeOf( mesh, index ) );
				removed.Add( index );
				continue;
			}

			// The face's own plane, from its corners in order, so it faces the way the face does
			var normal = NewellNormal( corners );
			if ( normal.Length < 0.0001f ) continue;
			normal = normal.Normal;
			var flat = true;
			foreach ( var c in corners )
			{
				if ( MathF.Abs( DestructionMath.Dot( c - corners[0], normal ) ) > 0.05f ) { flat = false; break; }
			}
			// Its plane passes the volume by
			if ( flat && MathF.Abs( DestructionMath.Dot( normal, volume.Centre - corners[0] ) ) > volume.Outer + 0.1f ) continue;
			var uvs = mesh.GetFaceTextureCoords( face );

			// What's clipped: the face itself if it's flat and convex. Otherwise its triangles - in the face's
			// plane when it's flat, each in its own when it isn't.
			subjects.Clear();
			subjectFrames.Clear();
			subjectMaps.Clear();
			if ( flat && (corners.Count == 3 || IsConvexFace( corners, normal )) )
			{
				AddSubject( corners.ToArray(), normal, corners, uvs, subjects, subjectFrames, subjectMaps );
			}
			else
			{
				tris.Clear();
				mesh.AppendFaceVertices( face, tx, tris );
				// (A face added since the mesh was last rebuilt has no triangles yet)
				if ( tris.Count == 0 )
				{
					for ( int k = 1; k + 1 < corners.Count; k++ )
					{
						tris.Add( corners[0] );
						tris.Add( corners[k] );
						tris.Add( corners[k + 1] );
					}
				}
				for ( int i = 0; i + 2 < tris.Count; i += 3 )
				{
					var tri = new Vector3[] { tris[i], tris[i + 1], tris[i + 2] };
					var tn = DestructionMath.Cross( tri[1] - tri[0], tri[2] - tri[0] );
					if ( tn.Length < 0.0001f ) continue;
					if ( DestructionMath.Dot( tn, normal ) < 0f ) tn = -tn;
					AddSubject( tri, flat ? normal : tn.Normal, corners, uvs, subjects, subjectFrames, subjectMaps );
				}
			}

			// The part of each that's in the volume, noting its edges as rim
			var material = mesh.GetFaceMaterial( face );
			var shade = ShadeOf( mesh, index );
			holes.Clear();
			var hit = false;
			for ( int s = 0; s < subjects.Count; s++ )
			{
				var hole = PartInside( volume, crossing, subjects[s], subjectFrames[s * 3], subjectFrames[s * 3 + 1], subjectFrames[s * 3 + 2], material, subjectMaps[s], IsLiningShade( shade ) );
				holes.Add( hole );
				if ( _collecting && hole is not null ) CollectPart( hole, subjectFrames[s * 3], subjectFrames[s * 3 + 1], subjectFrames[s * 3 + 2], material, subjectMaps[s], shade );
				hit |= hole is not null;
			}
			if ( !hit ) continue;

			for ( int s = 0; s < subjects.Count; s++ )
			{
				var cut = new List<Vector2[]>();
				if ( holes[s] is null ) cut.Add( subjects[s] );
				else CutSubject( subjects[s], holes[s], cell, cut );

				foreach ( var piece in cut )
				{
					pieces.Add( piece );
					frames.Add( subjectFrames[s * 3] );
					frames.Add( subjectFrames[s * 3 + 1] );
					frames.Add( subjectFrames[s * 3 + 2] );
					materials.Add( material );
					maps.Add( subjectMaps[s] );
					shades.Add( shade );
				}
			}
			removed.Add( index );
		}

		if ( removed.Count == 0 ) return false;

		RememberOriginal( mc );
		foreach ( var index in removed ) _index.Remove( mesh, index );
		// Straight from their numbers: going through every face of the mesh to find them, in script, was most
		// of the cost of a hole in a wall that already has a lot of them
		// (That takes their corners with them too.)
		RemoveFaces( mesh, removed );

		var added = new List<int>();
		AddPieces( mesh, tx, pieces, frames, materials, maps, shades, added );
		_index.AddFaces( mesh, tx, added );
		return true;
	}

	/// <summary>
	/// The colour a face was given. Only linings are, so it also tells them from the map's own faces.
	/// </summary>
	static Color32 ShadeOf( PolygonMesh mesh, int index )
	{
		foreach ( var he in mesh.GetFaceEdges( mesh.FaceHandleFromIndex( index ) ) ) return mesh.GetVertexColor( he );
		return default;
	}

	static bool IsLiningShade( Color32 shade ) => shade.a > 0 && shade.r < 255;

	/// <summary>
	/// Is there a face of the map itself, not a lining, at this point of a mesh?
	/// </summary>
	bool IsOriginalFace( MeshComponent mc, Vector3 point, Vector3 normal ) => HasFace( mc, point, normal, false );

	/// <summary>
	/// Is there a face of the map itself at this point of a mesh? Or of a laser's lining, if that's asked for.
	/// </summary>
	bool HasFace( MeshComponent mc, Vector3 point, Vector3 normal, bool laser )
	{
		var near = new List<int>();
		var corners = new List<Vector3>();
		_index.Near( mc.Mesh, mc.WorldTransform, point, 0.5f, near );
		foreach ( var index in near )
		{
			var face = mc.Mesh.FaceHandleFromIndex( index );
			if ( mc.Mesh.GetFaceEdges( face ).Length < 3 ) continue;
			var shade = ShadeOf( mc.Mesh, index );
			if ( laser ? shade.r != LaserShade.r || shade.g != LaserShade.g : IsLiningShade( shade ) ) continue;
			corners.Clear();
			foreach ( var vert in mc.Mesh.GetFaceVertices( face ) ) corners.Add( DestructionMath.ToWorld( mc.WorldTransform, mc.Mesh.GetVertexPosition( vert ) ) );
			var n = NewellNormal( corners ).Normal;
			if ( DestructionMath.Dot( n, normal ) > 0.9f && MathF.Abs( DestructionMath.Dot( point - corners[0], n ) ) < 0.5f ) return true;
		}
		return false;
	}

	/// <summary>
	/// The part of a piece of a face that's inside the volume, or null if there's none. Its edges on the volume's
	/// surface are added to the rim.
	/// </summary>
	Vector2[] PartInside( DestructionVolume volume, List<int> crossing, Vector2[] subject, Vector3 origin, Vector3 u, Vector3 v, Material material, Vector3[] map, bool lining )
	{
		var poly = new List<Vector2>();
		var tags = new List<int>();
		var normal = DestructionMath.Cross( u, v );
		if ( crossing.Count > 0 && crossing.Count <= 24 && !_sections.ContainsKey( SectionKey( origin, normal ) ) )
		{
			// Only a few planes to clip it by
			foreach ( var p in subject ) { poly.Add( p ); tags.Add( -1 ); }
			foreach ( var i in crossing )
			{
				var n = volume.Normals[i];
				DestructionPolygon.ClipTagged( poly, tags, DestructionMath.Dot( n, u ), DestructionMath.Dot( n, v ), volume.Distances[i] - DestructionMath.Dot( n, origin ), i );
				if ( poly.Count < 3 ) return null;
			}
		}
		else
		{
			// The volume's whole cross-section, clipped by the subject's sides
			var slot = SectionSlot( volume, origin, u, v, normal );
			poly.AddRange( _sectionPolys[slot] );
			tags.AddRange( _sectionTags[slot] );
			for ( int i = 0; i < subject.Length && poly.Count >= 3; i++ )
			{
				var p = subject[i];
				var edge = subject[(i + 1) % subject.Length] - p;
				if ( edge.Length < 0.001f ) continue;
				edge = edge.Normal;
				// Left of the edge is inside
				DestructionPolygon.ClipTagged( poly, tags, edge.y, -edge.x, edge.y * p.x - edge.x * p.y, -1 );
			}
			if ( poly.Count < 3 ) return null;
		}

		var hole = poly.ToArray();
		if ( DestructionPolygon.Area2( hole ) < DestructionPolygon.MinArea ) return null;

		var length = 0f;
		for ( int i = 0; i < hole.Length; i++ )
		{
			if ( tags[i] < 0 ) continue;
			var a = To3D( hole[i], origin, u, v );
			var b = To3D( hole[(i + 1) % hole.Length], origin, u, v );
			var piece = (a - b).Length;
			if ( piece < 0.01f ) continue;
			// Maps draw some faces that are buried in something solid. What's in front of those isn't open.
			if ( !lining && _compiled.IsInBlock( (a + b) * 0.5f + normal * 0.5f ) ) continue;
			_rimFace.Add( tags[i] );
			_rim.Add( a );
			_rim.Add( b );
			_rim.Add( normal );
			length += piece;
		}
		_rimAway += normal * length;
		if ( material is null ) return hole;

		_rimLength[material] = (_rimLength.ContainsKey( material ) ? _rimLength[material] : 0f) + length;
		if ( map is not null && !_rimTexture.ContainsKey( material ) )
		{
			var repeats = new Vector2( new Vector2( map[0].x, map[0].y ).Length, new Vector2( map[1].x, map[1].y ).Length );
			if ( repeats.x > 0.0001f && repeats.y > 0.0001f && repeats.x < 1f && repeats.y < 1f ) _rimTexture[material] = repeats;
		}
		return hole;
	}

	static Vector3 SectionKey( Vector3 origin, Vector3 normal ) => (origin + normal * 1000f + new Vector3( 0.013f, 0.013f, 0.013f )).SnapToGrid( 0.05f );

	/// <summary>
	/// Where the volume crosses this plane, worked out the first time it's asked for.
	/// </summary>
	int SectionSlot( DestructionVolume volume, Vector3 origin, Vector3 u, Vector3 v, Vector3 normal )
	{
		var key = SectionKey( origin, normal );
		int slot;
		if ( _sections.TryGetValue( key, out slot ) && (_sectionFrames[slot * 2] - u).Length < 0.0001f && (_sectionFrames[slot * 2 + 1] - origin).Length < 0.005f ) return slot;

		slot = _sectionPolys.Count;
		_sections[key] = slot;
		_sectionFrames.Add( u );
		_sectionFrames.Add( origin );
		var poly = new List<Vector2>();
		var tags = new List<int>();
		volume.Section( origin, u, v, poly, tags );
		_sectionPolys.Add( poly );
		_sectionTags.Add( tags );
		return slot;
	}

	/// <summary>
	/// A polygon's normal from its corners in order (Newell's method): faces are seen from the side it points to.
	/// </summary>
	static Vector3 NewellNormal( List<Vector3> p )
	{
		var n = Vector3.Zero;
		for ( int i = 0; i < p.Count; i++ )
		{
			var a = p[i];
			var b = p[(i + 1) % p.Count];
			n += new Vector3( (a.y - b.y) * (a.z + b.z), (a.z - b.z) * (a.x + b.x), (a.x - b.x) * (a.y + b.y) );
		}
		return n;
	}

	static bool IsConvexFace( List<Vector3> corners, Vector3 normal )
	{
		var u = FrameU( normal );
		var v = DestructionMath.Cross( normal, u );
		var poly = new Vector2[corners.Count];
		for ( int i = 0; i < poly.Length; i++ ) poly[i] = To2D( corners[i], Vector3.Zero, u, v );
		return DestructionPolygon.Area2( poly ) > 0f && DestructionPolygon.IsConvex( poly );
	}

	/// <summary>
	/// Get part of a face ready to clip: flattened into the plane with this normal, counter-clockwise, with
	/// the plane's origin and axes and the face's texture mapping in that plane.
	/// </summary>
	static void AddSubject( Vector3[] points, Vector3 normal, List<Vector3> faceCorners, Vector2[] uvs, List<Vector2[]> subjects, List<Vector3> frames, List<Vector3[]> maps )
	{
		var u = FrameU( normal );
		var v = DestructionMath.Cross( normal, u );
		var origin = normal * DestructionMath.Dot( normal, points[0] );

		var poly = new Vector2[points.Length];
		for ( int i = 0; i < poly.Length; i++ ) poly[i] = To2D( points[i], origin, u, v );
		if ( DestructionPolygon.Area2( poly ) < DestructionPolygon.MinArea ) return;

		var flattened = new Vector2[faceCorners.Count];
		for ( int i = 0; i < flattened.Length; i++ ) flattened[i] = To2D( faceCorners[i], origin, u, v );

		subjects.Add( poly );
		frames.Add( origin );
		frames.Add( u );
		frames.Add( v );
		maps.Add( FitTextureMap( flattened, uvs ) );
	}

	/// <summary>
	/// One convex piece of a face minus the hole. Pieces bigger than a grid cell are first cut down: the part
	/// inside the block of cells around the hole is split cell by cell, the rest is kept whole. That keeps the
	/// pieces near holes small, so later holes nearby only ever touch a few of them.
	/// </summary>
	static void CutSubject( Vector2[] subject, Vector2[] hole, float cell, List<Vector2[]> output )
	{
		var min = DestructionPolygon.Min( subject );
		var max = DestructionPolygon.Max( subject );
		var small = MathF.Floor( min.x / cell ) == MathF.Floor( (max.x - 0.01f) / cell )
			&& MathF.Floor( min.y / cell ) == MathF.Floor( (max.y - 0.01f) / cell );
		if ( small )
		{
			output.AddRange( DestructionPolygon.Subtract( subject, hole ) );
			return;
		}

		// The block of cells covering where the hole and the piece overlap
		var holeMin = DestructionPolygon.Min( hole );
		var holeMax = DestructionPolygon.Max( hole );
		var lo = new Vector2( MathF.Max( min.x, holeMin.x ), MathF.Max( min.y, holeMin.y ) );
		var hi = new Vector2( MathF.Min( max.x, holeMax.x ), MathF.Min( max.y, holeMax.y ) );
		var blockMin = new Vector2( MathF.Floor( lo.x / cell ) * cell, MathF.Floor( lo.y / cell ) * cell );
		var blockMax = new Vector2( MathF.Ceiling( hi.x / cell ) * cell, MathF.Ceiling( hi.y / cell ) * cell );

		// Outside the block: kept as it is
		output.AddRange( DestructionPolygon.Subtract( subject, DestructionPolygon.Box( blockMin, blockMax ) ) );

		// Inside it: cell by cell
		var inside = DestructionPolygon.ClipToBox( subject, blockMin, blockMax );
		if ( inside.Length < 3 ) return;
		for ( var x = blockMin.x; x < blockMax.x - 0.01f; x += cell )
		{
			// Cells between these are wholly inside the hole. Nothing's left of them, so don't clip them.
			var left = Span( hole, x );
			var right = Span( hole, x + cell );
			var goneFrom = MathF.Max( left.x, right.x );
			var goneTo = MathF.Min( left.y, right.y );
			for ( var y = blockMin.y; y < blockMax.y - 0.01f; y += cell )
			{
				if ( y >= goneFrom && y + cell <= goneTo ) continue;

				var piece = DestructionPolygon.ClipToBox( inside, new Vector2( x, y ), new Vector2( x + cell, y + cell ) );
				if ( piece.Length < 3 || DestructionPolygon.Area2( piece ) < DestructionPolygon.MinArea ) continue;

				if ( DestructionPolygon.Overlaps( piece, hole ) ) output.AddRange( DestructionPolygon.Subtract( piece, hole ) );
				else output.Add( piece );
			}
		}
	}

	/// <summary>
	/// Where a convex polygon starts and ends along the line at this x. Ends before it starts if it misses it.
	/// </summary>
	static Vector2 Span( Vector2[] poly, float x )
	{
		var from = DestructionMath.Huge;
		var to = -DestructionMath.Huge;
		for ( int i = 0; i < poly.Length; i++ )
		{
			var a = poly[i];
			var b = poly[(i + 1) % poly.Length];
			if ( (a.x < x) == (b.x < x) ) continue;
			var y = a.y + (b.y - a.y) * (x - a.x) / (b.x - a.x);
			from = MathF.Min( from, y );
			to = MathF.Max( to, y );
		}
		return new Vector2( from, to );
	}

	/// <summary>
	/// The affine map from the plane to a face's texture coordinates, as two rows (s and t, each
	/// x, y, constant) - or null if it can't be worked out, and the piece gets grid-aligned texturing instead.
	/// </summary>
	static Vector3[] FitTextureMap( Vector2[] poly, Vector2[] uvs )
	{
		if ( uvs is null || uvs.Length != poly.Length ) return null;

		// The three corners spanning the most area
		var best = 0f;
		var bj = 1;
		var bk = 2;
		for ( int j = 1; j < poly.Length; j++ )
		{
			for ( int k = j + 1; k < poly.Length; k++ )
			{
				var area = MathF.Abs( (poly[j].x - poly[0].x) * (poly[k].y - poly[0].y) - (poly[k].x - poly[0].x) * (poly[j].y - poly[0].y) );
				if ( area > best ) { best = area; bj = j; bk = k; }
			}
		}
		if ( best < 0.001f ) return null;

		var e1 = poly[bj] - poly[0];
		var e2 = poly[bk] - poly[0];
		var det = e1.x * e2.y - e2.x * e1.y;
		var d1 = uvs[bj] - uvs[0];
		var d2 = uvs[bk] - uvs[0];

		// [d1 d2] = M [e1 e2], so M = [d1 d2] [e1 e2]^-1
		var sx = (d1.x * e2.y - d2.x * e1.y) / det;
		var sy = (d2.x * e1.x - d1.x * e2.x) / det;
		var tx = (d1.y * e2.y - d2.y * e1.y) / det;
		var ty = (d2.y * e1.x - d1.y * e2.x) / det;
		var s0 = uvs[0].x - sx * poly[0].x - sy * poly[0].y;
		var t0 = uvs[0].y - tx * poly[0].x - ty * poly[0].y;
		return new Vector3[] { new Vector3( sx, sy, s0 ), new Vector3( tx, ty, t0 ) };
	}

	/// <summary>
	/// Add convex pieces of faces back into the mesh, each textured like the face it came from. Its plane's
	/// axes make it face the way that face did. Adding corners costs more the bigger the mesh, so they all go
	/// in at once.
	/// </summary>
	static void AddPieces( PolygonMesh mesh, Transform tx, List<Vector2[]> pieces, List<Vector3> frames, List<Material> materials, List<Vector3[]> maps, List<Color32> shades, List<int> added )
	{
		// A corner on a side would only make a triangle with no area, or be left unused
		for ( int i = 0; i < pieces.Count; i++ ) pieces[i] = DestructionPolygon.WithoutStraightCorners( pieces[i] );

		var same = DestructionMath.IsIdentity( tx );
		var local = new List<Vector3>();
		for ( int i = 0; i < pieces.Count; i++ )
		{
			if ( pieces[i].Length < 3 ) continue;
			var origin = frames[i * 3];
			var u = frames[i * 3 + 1];
			var v = frames[i * 3 + 2];
			foreach ( var p in pieces[i] )
			{
				var at = origin + u * p.x + v * p.y;
				local.Add( same ? at : DestructionMath.ToLocal( tx, at ) );
			}
		}
		var h = mesh.AddVertices( local.ToArray() );

		var first = 0;
		for ( int i = 0; i < pieces.Count; i++ )
		{
			var piece = pieces[i];
			var map = maps[i];
			if ( piece.Length < 3 ) continue;

			// Quads stay quads, anything else is a fan of triangles
			var quad = piece.Length == 4;
			var count = quad ? 1 : piece.Length - 2;
			for ( int k = 0; k < count; k++ )
			{
				var b = quad ? 1 : k + 1;
				var c = quad ? 2 : k + 2;

				var face = quad ? mesh.AddFace( h[first], h[first + 1], h[first + 2], h[first + 3] ) : mesh.AddFace( h[first], h[first + b], h[first + c] );
				added.Add( int.Parse( face.ToString() ) );
				if ( materials[i] is not null ) mesh.SetFaceMaterial( face, materials[i] );
				if ( IsLiningShade( shades[i] ) )
					foreach ( var he in mesh.GetFaceEdges( face ) ) mesh.SetVertexColor( he, shades[i] );

				if ( map is null )
				{
					mesh.TextureAlignToGrid( tx, face );
					continue;
				}

				var coords = new List<Vector2>();
				coords.Add( MapTexture( map, piece[0] ) );
				coords.Add( MapTexture( map, piece[b] ) );
				coords.Add( MapTexture( map, piece[c] ) );
				if ( quad ) coords.Add( MapTexture( map, piece[3] ) );
				mesh.SetFaceTextureCoords( face, coords );
			}
			first += piece.Length;
		}
	}

	static Vector2 MapTexture( Vector3[] map, Vector2 p ) => new Vector2( map[0].x * p.x + map[0].y * p.y + map[0].z, map[1].x * p.x + map[1].y * p.y + map[1].z );

	//
	// Linings
	//

	/// <summary>
	/// Bullet hole linings are a little darker than the surface, which reads as depth; blast craters are
	/// scorched a bit less.
	/// </summary>
	static readonly Color32[] Shades = { new Color( 0.35f, 0.33f, 0.31f ).ToColor32(), new Color( 0.5f, 0.47f, 0.44f ).ToColor32() };

	/// <summary>Burnt. No other lining is this colour, so it also tells where a laser has been.</summary>
	static readonly Color32 LaserShade = new Color( 0.2f, 0.17f, 0.15f ).ToColor32();

	/// <summary>The lining of a crater in soil, which is made of earth (see EarthMaterial): nearly as it is.</summary>
	static readonly Color32 SoilShade = new Color( 0.86f, 0.83f, 0.8f ).ToColor32();

	/// <summary>
	/// Add a hole's lining to a map mesh, with the texture the same size as on the surface around it.
	/// </summary>
	void AddLining( MeshComponent mc, List<Vector3[]> polys, Material material, Vector2 texture, Color32 shade )
	{
		var mesh = mc.Mesh;
		var tx = mc.WorldTransform;

		// Broken rock and earth aren't one even colour: each face of a blast's lining is a little lighter or darker.
		// (Not a bullet's, which is too small to tell, or a laser's, whose colour says what it is.)
		var uneven = (shade.r == Shades[1].r && shade.g == Shades[1].g) || shade.r == SoilShade.r;

		// Faces share corners, so the lining is lit as one smooth piece
		var numbers = new Dictionary<Vector3, int>();
		var local = new List<Vector3>();
		var corners = new List<int>();
		var same = DestructionMath.IsIdentity( tx );
		foreach ( var poly in polys )
		{
			foreach ( var p in poly )
			{
				var key = p.SnapToGrid( 0.02f );
				if ( !numbers.ContainsKey( key ) )
				{
					numbers[key] = local.Count;
					local.Add( same ? p : DestructionMath.ToLocal( tx, p ) );
				}
				corners.Add( numbers[key] );
			}
		}
		if ( local.Count == 0 ) return;
		var h = mesh.AddVertices( local.ToArray() );

		var added = new List<int>();
		var first = 0;
		foreach ( var poly in polys )
		{
			// Quads stay quads, anything else (they're convex) becomes a fan of triangles
			var quad = poly.Length == 4;
			var count = quad ? 1 : poly.Length - 2;
			var normal = DestructionMath.Cross( poly[1] - poly[0], poly[2] - poly[0] );
			var tone = uneven ? Uneven( shade, poly[0] + poly[1] + poly[2] ) : shade;
			for ( int k = 0; k < count; k++ )
			{
				var b = quad ? 1 : k + 1;
				var c = quad ? 2 : k + 2;
				var i0 = corners[first];
				var i1 = corners[first + b];
				var i2 = corners[first + c];
				var i3 = quad ? corners[first + 3] : -1;
				// Too thin to have any area
				if ( i0 == i1 || i1 == i2 || i0 == i2 || (quad && (i3 == i0 || i3 == i1 || i3 == i2)) ) continue;

				var face = quad ? mesh.AddFace( h[i0], h[i1], h[i2], h[i3] ) : mesh.AddFace( h[i0], h[i1], h[i2] );
				var index = int.Parse( face.ToString() );
				if ( index < 0 )
				{
					// An edge can't have more than two faces. Then this one gets corners of its own.
					var own = mesh.AddVertices( quad ? new Vector3[] { local[i0], local[i1], local[i2], local[i3] } : new Vector3[] { local[i0], local[i1], local[i2] } );
					face = quad ? mesh.AddFace( own[0], own[1], own[2], own[3] ) : mesh.AddFace( own[0], own[1], own[2] );
					index = int.Parse( face.ToString() );
					if ( index < 0 ) continue;
				}
				added.Add( index );
				if ( material is not null ) mesh.SetFaceMaterial( face, material );

				var coords = new List<Vector2>();
				coords.Add( LiningTexture( poly[0], normal, texture ) );
				coords.Add( LiningTexture( poly[b], normal, texture ) );
				coords.Add( LiningTexture( poly[c], normal, texture ) );
				if ( quad ) coords.Add( LiningTexture( poly[3], normal, texture ) );
				mesh.SetFaceTextureCoords( face, coords );
				foreach ( var he in mesh.GetFaceEdges( face ) ) mesh.SetVertexColor( he, tone );
			}
			first += poly.Length;
		}

		_index.AddFaces( mesh, tx, added );
		_liningFaces = added.Count;
	}

	/// <summary>
	/// A shade made lighter or darker by up to a sixth, the same for the same place on every machine.
	/// </summary>
	static Color32 Uneven( Color32 shade, Vector3 at )
	{
		var wave = MathF.Sin( at.x * 12.9898f + at.y * 78.233f + at.z * 37.719f ) * 43758.547f;
		var by = 0.84f + (wave - MathF.Floor( wave )) * 0.32f;
		return new Color( MathF.Min( shade.r * by / 255f, 0.99f ), MathF.Min( shade.g * by / 255f, 0.99f ), MathF.Min( shade.b * by / 255f, 0.99f ) ).ToColor32();
	}

	/// <summary>
	/// Texture a lining from whichever of the world's axes it faces most.
	/// </summary>
	static Vector2 LiningTexture( Vector3 p, Vector3 normal, Vector2 repeats ) => DestructionCompiledMap.WorldTextureCoord( p, normal ) * repeats;

	//
	// Things that hit the map hard. A car, or anything else heavy and fast enough, breaks what it runs into: a hole
	// right through if that's thin enough for how hard it hits, big enough for the thing to carry on through it, and
	// a dent if not.
	//
	// It has to be seen coming. By the time something has hit a wall it has stopped, and a hole then is too late to
	// go through. So the host looks a little way ahead of everything that's moving fast, and breaks the wall just
	// before it gets there. That hole is made at once and in one piece, not a step at a time like a blast's, so the
	// way is clear when the thing arrives; the lumps around it follow.
	//
	// It can still be too late: for a car driven by someone else, whose own machine hears about the hole a moment
	// after its car hit the wall. So whoever moves the thing is also told what speed it should come out with, and
	// gives it that when its own hole is made. It's a bit less than it went in with: going through costs something.
	//

	/// <summary>How fast something has to be going into a surface to break it, in units a second.</summary>
	public const float BreakSpeed = 400f;
	/// <summary>
	/// And how hard it has to hit: its mass times that speed. A melon thrown as hard as you like does nothing. (For
	/// scale: a buggy is 1400, a crate a couple of hundred, so a buggy at 450 just gets through a 32 unit wall.)
	/// </summary>
	const float BreakPower = 30000f;
	/// <summary>How far ahead of something to look, in seconds, at least.</summary>
	const float BreakAhead = 0.1f;
	/// <summary>It goes through a unit of wall for each this much of how hard it hits, up to this thick.</summary>
	const float PowerPerUnit = 18000f;
	const float MostThrough = 96f;
	const int MostBreaksPerSecond = 6;
	/// <summary>Nothing lower than this above the bottom of what's moving is in its way.</summary>
	const float StepOver = 26f;
	/// <summary>Skins of a wall this close behind each other are gone through as one.</summary>
	const float LayerGap = 48f;

	// Host: the bodies that were moving fast when they were last all looked at, which is only every few frames
	readonly List<Rigidbody> _fast = new();
	int _fastScan;
	readonly Dictionary<GameObject, float> _nextBreak = new();
	readonly Dictionary<GameObject, Vector3> _lastBreak = new();
	// (Where each thing someone else moves was, and when: this machine isn't told how fast those go)
	readonly Dictionary<Rigidbody, Vector3> _lastPlace = new();
	readonly Dictionary<Rigidbody, float> _lastSeen = new();
	int _breaksThisSecond;
	RealTimeSince _breakSecond;
	/// <summary>When the search for loose pieces may carry on.</summary>
	float _looseAfter;

	void WatchFast()
	{
		if ( _breakSecond > 1f ) { _breakSecond = 0; _breaksThisSecond = 0; }

		_fastScan--;
		if ( _fastScan <= 0 )
		{
			_fastScan = 3;
			_fast.Clear();
			var nearly = BreakSpeed * 0.6f;
			foreach ( var body in Scene.GetAllComponents<Rigidbody>() )
			{
				var velocity = SpeedOf( body );
				if ( velocity.x * velocity.x + velocity.y * velocity.y + velocity.z * velocity.z >= nearly * nearly ) _fast.Add( body );
			}
			if ( _nextBreak.Count > 64 ) { _nextBreak.Clear(); _lastBreak.Clear(); }
			if ( _lastPlace.Count > 256 ) { _lastPlace.Clear(); _lastSeen.Clear(); }
		}

		foreach ( var body in _fast )
			if ( body.IsValid() ) LookAhead( body );
	}

	/// <summary>
	/// How fast a body is going. For one that another machine moves, that's worked out from where it was last time.
	/// </summary>
	Vector3 SpeedOf( Rigidbody body )
	{
		if ( !body.IsProxy ) return body.Velocity;

		var now = Time.Now;
		var place = body.WorldPosition;
		var velocity = body.Velocity;
		float seen;
		if ( _lastSeen.TryGetValue( body, out seen ) && now - seen > 0.001f && now - seen < 0.5f )
		{
			var moved = (place - _lastPlace[body]) / (now - seen);
			if ( moved.Length > velocity.Length ) velocity = moved;
		}
		_lastPlace[body] = place;
		_lastSeen[body] = now;
		return velocity;
	}

	/// <summary>
	/// Host: is this about to hit the map hard? Then break what it's about to hit.
	/// </summary>
	void LookAhead( Rigidbody body )
	{
		var velocity = SpeedOf( body );
		var speed = velocity.Length;
		if ( speed < BreakSpeed ) return;

		// Not people, and not what's fallen out of the map already
		var go = body.GameObject;
		if ( go.Tags.Has( "player" ) || go.Tags.Has( ChunkTag ) || go.Tags.Has( LooseningTag ) || go.Tags.Has( DestructionCompiledMap.Fallen ) ) return;
		var mass = MathF.Min( body.Mass, 3000f );
		if ( mass * speed < BreakPower || _breaksThisSecond >= MostBreaksPerSecond ) return;

		// How big it is across: its two smaller sides, whichever way it's turned
		var size = go.GetLocalBounds().Size * go.WorldScale;
		var longest = MathF.Max( size.x, MathF.Max( size.y, size.z ) );
		var across = MathF.Sqrt( MathF.Max( size.x * size.x + size.y * size.y + size.z * size.z - longest * longest, 1f ) ) * 0.5f;

		// The way it's going, as far as it gets in the time a hole takes: from its middle, from both sides, and from
		// low down on both sides, because what's in the way can be a post that the middle would pass. Not so low
		// that it finds a kerb, though: a car drives over that.
		var heading = velocity / speed;
		var bounds = go.GetBounds();
		var from = bounds.Center;
		// (Further when frames are slow: it's the number of frames that a hole takes)
		var reach = bounds.Size.Length * 0.5f + speed * MathF.Max( BreakAhead, Time.Delta * 5f );
		var side = DestructionMath.Cross( Vector3.Up, heading );
		side = (side.Length < 0.1f ? Vector3.Right : side.Normal) * (across * 0.55f);
		var low = Vector3.Down * (MathF.Abs( heading.z ) < 0.5f ? (from.z - bounds.Mins.z - StepOver).Clamp( 0f, across * 0.5f ) : 0f);

		var nearest = reach;
		var normal = Vector3.Zero;
		var hit = Vector3.Zero;
		for ( int i = 0; i < 5; i++ )
		{
			var start = from + (i == 0 ? Vector3.Zero : i == 1 ? side : i == 2 ? -side : i == 3 ? side + low : low - side);
			var tr = TraceMap( start, start + heading * reach );
			// (Only if it's clearly nearer than what the middle is heading for: that's where the hole goes)
			if ( !tr.Hit || tr.StartedSolid || tr.Distance >= nearest - (i == 0 ? 0f : 3f) ) continue;
			// Only what it's going into counts, not what it scrapes along or drives up
			if ( -DestructionMath.Dot( heading, tr.Normal ) < 0.7f ) continue;
			nearest = tr.Distance;
			normal = tr.Normal;
			hit = tr.HitPosition;
		}
		if ( normal == Vector3.Zero ) return;
		var into = -DestructionMath.Dot( heading, normal ) * speed;
		if ( into < BreakSpeed || mass * into < BreakPower ) return;

		// Once for each thing it hits: it's still on its way to this one for a few frames. After a dent, nothing for
		// a while wherever it is: it isn't going through, and would only dig as long as it's pushed.
		float next;
		if ( _nextBreak.TryGetValue( go, out next ) && Time.Now < next && (_lastBreak[go] == Vector3.Zero || (_lastBreak[go] - hit).Length < 48f) ) return;
		_breaksThisSecond++;
		var through = Break( go, hit, from + heading * nearest, normal, velocity, mass * into, across );
		_nextBreak[go] = Time.Now + (through ? 0.35f : 0.8f);
		_lastBreak[go] = through ? hit : Vector3.Zero;
	}

	/// <summary>
	/// Host: something this big across is about to hit the map this hard. <paramref name="position"/> is where it
	/// touches first, <paramref name="middle"/> where its middle gets to: the hole it goes through is around that.
	/// True if it's going through, false if it only makes a dent.
	/// </summary>
	bool Break( GameObject go, Vector3 position, Vector3 middle, Vector3 normal, Vector3 velocity, float power, float across )
	{
		// Everything it has to get through: a wall is often two skins with a gap between, and a hole in the first
		// alone would only let it as far as the second
		var thickness = 0f;
		var solid = 0f;
		var at = position;
		for ( int layer = 0; layer < 4; layer++ )
		{
			var one = MeasureThickness( at, normal );
			if ( one >= Solid )
			{
				if ( layer == 0 ) solid = Solid;
				break;
			}
			solid += one;
			thickness = DestructionMath.Dot( position - at, normal ) + one;
			var behind = at - normal * (one + 0.5f);
			var next = TraceMap( behind, behind - normal * LayerGap );
			if ( !next.Hit || next.StartedSolid || DestructionMath.Dot( next.Normal, normal ) < 0.5f ) break;
			at = next.HitPosition;
		}

		Log.Info( $"WorldDestruction: {go.Name} hits {position} at {velocity.Length:0}: {(solid >= Solid ? "solid" : $"{solid:0} thick")}, gets through {MathF.Min( power / PowerPerUnit, MostThrough ):0}" );
		if ( solid > MathF.Min( power / PowerPerUnit, MostThrough ) )
		{
			// Too thick to go through: a dent, the size of what hit it, smaller if it didn't hit all that hard
			SendBlasts( position + normal, (across * 0.8f * MathX.Remap( power, BreakPower, 600000f, 0.5f, 1f )).Clamp( MinRadius, 56f ) );
			return false;
		}

		// A hole it fits through. Where that's in a wall, the floor in front of it stays as it is, so the hole is
		// flat at the bottom: a car has to be able to drive through it.
		// (With room to spare: the hole's a rough shape, and what's coming isn't a ball)
		var radius = (across * 1.22f + 8f).Clamp( 12f, MaxRadius );
		// It also clears a little way past the wall, where there's often a post or a pipe right behind it. And the
		// floor on the far side can be a step higher: then the bottom of the hole slopes up to it, which leaves a ramp
		// where there'd be a kerb to hit at speed.
		var past = (across * 0.6f).Clamp( 16f, 48f );
		var floor = "";
		if ( MathF.Abs( normal.z ) < 0.5f )
		{
			var front = FloorAt( middle + normal * 12f, radius + 8f );
			var back = FloorAt( middle - normal * (thickness + past), radius + 8f );
			if ( front > NoFloor ) floor = $"{Written( front + 0.5f )};{Written( (back > NoFloor ? back : front) + 0.5f )};{Written( past )}";
		}

		_looseAfter = Time.Now + 0.6f;
		var id = _nextId++;
		RememberThrough( middle, normal, thickness, radius );
		Send( KindBreach, id, DestructionMath.V4( middle, radius ), DestructionMath.V4( normal, -thickness ), Game.Random.Int( 1, 2147483646 ), floor );
		Carry( go, velocity * (1f - (0.12f + thickness / 200f).Clamp( 0.12f, 0.5f )), id, middle );
		CheckLoose( middle, radius );
		return true;
	}

	/// <summary>
	/// How high the floor is under a point, or NoFloor if there's none within reach.
	/// </summary>
	float FloorAt( Vector3 point, float reach )
	{
		var down = TraceMap( point, point + Vector3.Down * reach );
		return down.Hit && !down.StartedSolid && down.Normal.z > 0.7f ? down.HitPosition.z : NoFloor;
	}

	// The things to carry on through a hole that's still to be made here: which hole, what, how fast and where, and
	// how many frames until it's given that speed (none yet while the hole isn't made)
	readonly List<int> _carryHole = new();
	readonly List<GameObject> _carryObject = new();
	readonly List<Vector3> _carrySpeed = new();
	readonly List<Vector3> _carryPlace = new();
	readonly List<float> _carryUntil = new();
	readonly List<int> _carryFrames = new();
	readonly List<int> _carryTries = new();
	/// <summary>The last hole of that kind made here, in case one's made before word of what goes through it comes.</summary>
	int _lastBreach;

	/// <summary>
	/// Something is going through a hole that's on its way: whoever moves it gives it this speed once the hole's made.
	/// </summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	static void Carry( GameObject go, Vector3 velocity, int hole, Vector3 position )
	{
		var system = GetCurrent();
		if ( system is null || !go.IsValid() ) return;
		system._carryHole.Add( hole );
		system._carryObject.Add( go );
		system._carrySpeed.Add( velocity );
		system._carryPlace.Add( position );
		system._carryUntil.Add( Time.Now + 2f );
		system._carryFrames.Add( system._lastBreach == hole ? DestructionCompiledMap.FramesToDraw : 0 );
		system._carryTries.Add( 0 );
	}

	/// <summary>
	/// The hole's made. What was going through it is sent on its way a few frames from now: a mesh that's been
	/// rebuilt takes that long to be solid in its new shape, and until then the wall is still there to run into.
	/// </summary>
	void CarryThrough( int hole )
	{
		_lastBreach = hole;
		for ( int i = 0; i < _carryHole.Count; i++ )
			if ( _carryHole[i] == hole && _carryFrames[i] == 0 && _carryTries[i] == 0 ) _carryFrames[i] = DestructionCompiledMap.FramesToDraw;
	}

	/// <summary>
	/// Every frame, on every machine: give what's due to go through a hole its speed, if it's this machine's to move.
	/// Once when the way is open, and once more a little later if it's still stuck.
	/// </summary>
	void UpdateCarried()
	{
		for ( int i = _carryHole.Count - 1; i >= 0; i-- )
		{
			if ( _carryUntil[i] < Time.Now )
			{
				ForgetCarried( i );
				continue;
			}
			if ( _carryFrames[i] == 0 ) continue;
			_carryFrames[i]--;
			if ( _carryFrames[i] > 0 ) continue;

			var go = _carryObject[i];
			var body = go.IsValid() ? go.GetComponent<Rigidbody>() : null;
			// (Not if it's somewhere else by now)
			if ( !body.IsValid() || body.IsProxy || (go.WorldPosition - _carryPlace[i]).Length > 400f )
			{
				ForgetCarried( i );
				continue;
			}

			var speed = _carrySpeed[i];
			var along = DestructionMath.Dot( body.Velocity, speed.Normal );
			// The first time whatever it's doing: going through costs speed even if it never touched. The second
			// only if something stopped it after all.
			if ( _carryTries[i] == 0 || along < speed.Length * 0.5f )
			{
				body.Velocity = speed;
				body.AngularVelocity = body.AngularVelocity * 0.3f;
			}
			_carryTries[i]++;
			if ( _carryTries[i] >= 2 ) ForgetCarried( i );
			else _carryFrames[i] = 6;
		}
	}

	void ForgetCarried( int i )
	{
		_carryHole.RemoveAt( i );
		_carryObject.RemoveAt( i );
		_carrySpeed.RemoveAt( i );
		_carryPlace.RemoveAt( i );
		_carryUntil.RemoveAt( i );
		_carryFrames.RemoveAt( i );
		_carryTries.RemoveAt( i );
	}

	/// <summary>
	/// Host: keep a map mesh as the map had it before its first cut, so a cleanup can put it back.
	/// </summary>
	void RememberOriginal( MeshComponent mc )
	{
		if ( Networking.IsHost && !_originals.ContainsKey( mc ) ) _originals[mc] = IsPiece( mc ) ? "" : Json.Serialize( mc.Mesh );
	}

	// Counted by LINQ rather than a loop here: script loops are slow, LINQ runs natively.
	static int CountFaces( PolygonMesh mesh ) => mesh.FaceHandles.Count();
	static int CountVertices( PolygonMesh mesh ) => mesh.VertexHandles.Count();

	//
	// Debris: a few chunks of what was hit thrown out of the hole, and dust. Every machine makes its own - it's
	// only for show, so it doesn't have to match, and isn't networked. The chunks are in physics, so they tumble and
	// come to rest by themselves, but tagged so they only touch the map and each other: players would trip over
	// them.
	//

	const int MaxDebris = 96;
	const float DebrisLife = 12f;
	/// <summary>They shrink away over this long at the end.</summary>
	const float DebrisFade = 0.5f;
	readonly List<GameObject> _debris = new();
	readonly List<float> _debrisDeath = new();
	Model _chunkModel;

	void SpawnDebris( Vector3 position, Vector3 away, Material material, int count, float size, float speed, bool earth = false, bool crumbs = false )
	{
		if ( _warming || count <= 0 ) return;

		if ( _chunkModel is null ) _chunkModel = Model.Load( "models/dev/box.vmdl" );
		if ( _chunkModel is null || _chunkModel.IsError ) return;
		if ( _compiled.IsBaked( material ) )
		{
			material = _compiled.Loose( material, position );
			earth = false;
		}
		if ( earth && EarthMaterial() is not null ) material = EarthMaterial();

		for ( int i = 0; i < count; i++ )
		{
			var direction = (away + Vector3.Random * 0.8f).Normal;
			// (Mostly small, with the odd big lump)
			var s = size * Game.Random.Float( 0.5f, 1.2f ) * (Game.Random.Float( 0f, 1f ) < 0.2f ? 1.8f : 1f);

			// One of the rocks, or a box until they're made
			var model = _chunkModel;
			if ( _rockMakers.Count > 0 )
			{
				var maker = _rockMakers[Game.Random.Int( 0, _rockMakers.Count - 1 )];
				var rock = maker.IsValid() ? maker.GetComponent<MeshComponent>()?.Model : null;
				if ( rock is not null && !rock.IsError ) model = rock;
			}
			var unit = MathF.Max( model.Bounds.Size.x, 0.01f );

			var go = new GameObject( false, "debris" );
			go.Flags |= GameObjectFlags.NotSaved;
			go.NetworkMode = NetworkMode.Never;
			go.Tags.Add( ChunkTag );
			go.WorldPosition = position + direction * s;
			go.WorldRotation = Rotation.Random;
			go.WorldScale = new Vector3( 1f, Game.Random.Float( 0.5f, 1f ), Game.Random.Float( 0.35f, 0.8f ) ) * (s / unit);

			var renderer = go.AddComponent<ModelRenderer>();
			renderer.Model = model;
			if ( material is not null ) renderer.MaterialOverride = material;
			renderer.Tint = earth ? EarthTint : new Color( 0.7f, 0.68f, 0.65f );
			var box = go.AddComponent<BoxCollider>();
			box.Center = model.Bounds.Center;
			box.Scale = model.Bounds.Size * 0.8f;
			var body = go.AddComponent<Rigidbody>();
			go.Enabled = true;
			body.Velocity = direction * speed * Game.Random.Float( 0.5f, 1f );
			body.AngularVelocity = Vector3.Random * 12f;

			_debris.Add( go );
			_debrisDeath.Add( Time.Now + (crumbs ? 1f : DebrisLife * Game.Random.Float( 0.7f, 1.2f )) );
			if ( crumbs )
			{
				go.Tags.Remove( ChunkTag );
				go.Tags.Add( LooseningTag );
			}
		}

		while ( _debris.Count > MaxDebris ) RemoveDebris( 0 );
	}

	void RemoveDebris( int i )
	{
		if ( _debris[i].IsValid() ) _debris[i].Destroy();
		_debris.RemoveAt( i );
		_debrisDeath.RemoveAt( i );
	}

	//
	// What rubble looks like. A few rough lumps of rock are made once, each as a mesh of its own far out of sight,
	// and every bit of debris shows one of those, in the material of whatever was hit.
	//

	const int RockShapes = 6;
	readonly List<GameObject> _rockMakers = new();

	void MakeRocks()
	{
		var rng = new Random( 77 );
		for ( int k = 0; k < RockShapes; k++ )
		{
			// Points all around, pushed in and out a bit, and flatter than it's wide
			var points = new Vector3[9 + k % 3];
			for ( int i = 0; i < points.Length; i++ )
			{
				var z = 1f - 2f * (i + 0.5f) / points.Length;
				var r = MathF.Sqrt( MathF.Max( 1f - z * z, 0f ) );
				var turn = i * 2.4f + rng.NextSingle() * 0.8f;
				var size = 0.5f * (0.7f + rng.NextSingle() * 0.45f);
				points[i] = new Vector3( MathF.Cos( turn ) * r, MathF.Sin( turn ) * r, z * 0.75f ) * size;
			}
			var shape = DestructionTopology.Hull( points );
			if ( shape is null ) continue;

			var mesh = new PolygonMesh();
			var h = mesh.AddVertices( points );
			foreach ( var f in shape.Faces )
			{
				var face = mesh.AddFace( h[f[0]], h[f[1]], h[f[2]] );
				if ( int.Parse( face.ToString() ) < 0 ) continue;
				var n = DestructionMath.Cross( points[f[1]] - points[f[0]], points[f[2]] - points[f[0]] );
				var coords = new List<Vector2>();
				for ( int c = 0; c < 3; c++ ) coords.Add( DestructionCompiledMap.WorldTextureCoord( points[f[c]], n ) * 0.08f + new Vector2( k * 0.37f, k * 0.61f ) );
				mesh.SetFaceTextureCoords( face, coords );
			}

			var go = new GameObject( false, "destruction rock" );
			go.Flags |= GameObjectFlags.NotSaved;
			go.NetworkMode = NetworkMode.Never;
			// (Anything with a mesh counts as part of the map unless it says otherwise)
			go.Tags.Add( DestructionCompiledMap.Fallen );
			go.WorldPosition = new Vector3( k * 8f, 0f, -60000f );
			var mc = go.AddComponent<MeshComponent>();
			mc.Collision = MeshComponent.CollisionType.None;
			mc.SmoothingAngle = 0f;
			mc.Mesh = mesh;
			go.Enabled = true;
			_rockMakers.Add( go );
		}
	}

	readonly Dictionary<Material, bool> _soilMaterials = new();

	/// <summary>
	/// Is this what soil looks like - grass, sand - or the earth under it? By its name, or its texture's: a copy
	/// made for a map from an older game is only called after the map.
	/// </summary>
	bool IsSoilMaterial( Material material )
	{
		if ( material is null ) return false;
		if ( _earth is not null && material == _earth ) return true;
		bool soil;
		if ( _soilMaterials.TryGetValue( material, out soil ) ) return soil;
		soil = IsSoilName( material.Name ) || IsSoilName( material.GetTexture( "g_tColor" )?.ResourcePath ?? "" );
		_soilMaterials[material] = soil;
		return soil;
	}

	/// <summary>
	/// (Only what the file itself is called, and only how that starts: plenty of walls are "brick_blend_dirt".)
	/// </summary>
	static bool IsSoilName( string path )
	{
		var name = path.ToLower();
		var slash = name.LastIndexOf( '/' );
		if ( slash >= 0 ) name = name.Substring( slash + 1 );
		return name.StartsWith( "grass" ) || name.StartsWith( "dirt" ) || name.StartsWith( "sand" ) || name.StartsWith( "mud" ) || name.StartsWith( "soil" ) || name.StartsWith( "gravel" ) || name.StartsWith( "snow" );
	}

	Material _earth;
	bool _earthLoaded;
	static readonly Color EarthTint = new Color( 0.9f, 0.86f, 0.8f );
	/// <summary>How much of the earth's texture there is to a unit: it's a photograph of about a yard of ground.</summary>
	const float EarthRepeats = 1f / 40f;

	/// <summary>
	/// What's under grass, sand and the like: the surface's own material would put grass on the inside of a crater,
	/// and there's no telling which materials a map has, so the addon brings its own. Null if that's missing: then
	/// it's the surface's own after all.
	/// </summary>
	Material EarthMaterial()
	{
		if ( _earthLoaded ) return _earth;
		_earthLoaded = true;
		var earth = Material.Load( "destruction/materials/earth.vmat" );
		if ( earth is not null && !earth.IsError ) _earth = earth;
		return _earth;
	}

	/// <summary>
	/// Take away the chunks whose time is up. They shrink to nothing first.
	/// </summary>
	void UpdateDebris()
	{
		if ( _debris.Count == 0 ) return;
		var now = Time.Now;
		var shrink = MathF.Max( 0f, 1f - Time.Delta * 3f / DebrisFade );
		for ( int i = _debris.Count - 1; i >= 0; i-- )
		{
			var left = _debrisDeath[i] - now;
			if ( left > DebrisFade ) continue;
			var go = _debris[i];
			if ( left < 0f || !go.IsValid() ) RemoveDebris( i );
			else go.WorldScale = go.WorldScale * shrink;
		}
	}

	//
	// Loose pieces. When holes cut a lump of wall off from everything around it, it falls.
	//
	// After every hole, the host looks at what's around it in 3D (see DestructionGrid): from the edges of the hole, what
	// connects to what? If a thin neck is all that holds something up, it's cut through on every machine like any other
	// hole, so what's left on both sides is lined, and it looks again. What isn't connected to anything is a set of whole
	// faces, so those are sent by number and place, and every machine takes them out of the map.
	//
	// They become a thing of their own that falls. Each machine lets it fall by itself, like debris, so it doesn't get
	// in anybody's way.
	//

	const int MaxChunks = 16;
	const float ChunkLife = 25f;
	readonly List<GameObject> _chunks = new();
	readonly List<float> _chunkDeath = new();
	readonly List<float> _chunkSpeed = new();
	readonly List<float> _chunkSize = new();
	/// <summary>When it's out of its hole, or 0 if it is already.</summary>
	readonly List<float> _chunkFree = new();
	const float PushSpeed = 110f;

	// Host: where to look for loose pieces, and how often thin necks were cut there already
	readonly List<Vector3> _checkPosition = new();
	readonly List<float> _checkRadius = new();
	readonly List<int> _checkTries = new();
	const int MostTries = 4;
	/// <summary>For a laser: where to start, because it doesn't leave the edges a hole does, and which way it went.</summary>
	readonly List<List<Vector3>> _checkSeeds = new();
	readonly List<Vector3> _checkWay = new();

	// How far it's got with the first of those
	const int StageNone = 0;
	const int StageEdges = 1;
	const int StageFollow = 2;
	const int StageTake = 3;
	int _stage;
	/// <summary>Is it looking again, with bigger cells, for something too big to follow with small ones?</summary>
	bool _wide;
	/// <summary>
	/// Is it having its first look, with cells half the size? That's for crumbs: a sliver left hanging a few units
	/// from the edge of a hole is in the same cell as the wall otherwise, and nothing to tell them apart.
	/// </summary>
	bool _fine = true;
	const float FineCell = 3f;
	const float FineSeed = 10f;
	const float FineBeside = 16f;
	const int FineLook = 300;
	/// <summary>
	/// How much of a frame looking may take, in milliseconds. The second look, for something big, takes its time:
	/// nobody's waiting for that the way they are for a lump right beside the hole. More when there's a lot still to
	/// look at, or it would never catch up with someone who keeps firing.
	/// </summary>
	float LookBudgetMs => (_wide ? 2f : 4f) + MathF.Min( _checkPosition.Count - 1, 4 );
	/// <summary>
	/// How many cells the first look follows before calling something held. Most of the work is finding out what's
	/// in each cell, so this is what a look costs.
	/// </summary>
	const int FirstLook = 600;

	void CheckLoose( Vector3 position, float radius )
	{
		// (What's been looked at so far has changed)
		_stage = StageNone;
		_wide = false;
		_fine = true;

		// Once is enough for a lot of hits in the same place
		for ( int i = _checkPosition.Count - 1; i >= 0; i-- )
		{
			if ( _checkSeeds[i].Count > 0 || (_checkPosition[i] - position).Length > radius * 0.5f || _checkRadius[i] > radius * 1.25f ) continue;
			_checkSeeds.RemoveAt( i );
			_checkWay.RemoveAt( i );
			_checkPosition.RemoveAt( i );
			_checkRadius.RemoveAt( i );
			_checkTries.RemoveAt( i );
		}

		// The last one first: that's where somebody's looking
		_checkPosition.Insert( 0, position );
		_checkRadius.Insert( 0, radius );
		_checkTries.Insert( 0, 0 );
		_checkSeeds.Insert( 0, new List<Vector3>() );
		_checkWay.Insert( 0, Vector3.Zero );
	}

	void NextCheck()
	{
		_checkPosition.RemoveAt( 0 );
		_checkRadius.RemoveAt( 0 );
		_checkTries.RemoveAt( 0 );
		_checkSeeds.RemoveAt( 0 );
		_checkWay.RemoveAt( 0 );
		_stage = StageNone;
		_wide = false;
		_fine = true;
	}

	/// <summary>
	/// Host, once everything is cut: look for loose pieces where holes were made. A few milliseconds a frame; true if
	/// there was something to do.
	/// </summary>
	bool FindLoose()
	{
		if ( _checkPosition.Count == 0 ) return false;
		RealTimeSince timer = 0;
		try
		{
			if ( _stage == StageNone ) StartLooking();
			if ( _stage == StageEdges ) FindEdges( timer );
			if ( _stage == StageFollow ) FollowEdges( timer );
			if ( _stage == StageTake ) SendFree();
		}
		catch ( Exception e )
		{
			Log.Warning( $"WorldDestruction: looking for loose pieces failed at {_stage}: {e.Message}" );
			NextCheck();
		}
		return true;
	}

	DestructionGrid _grid;
	readonly List<MeshComponent> _lookMeshes = new();
	int _lookAt;

	/// <summary>The middles of the lining around the hole. Whatever came loose has some of it.</summary>
	readonly List<Vector3> _edges = new();
	readonly List<int> _edgeMesh = new();
	readonly List<int> _edgeFace = new();
	/// <summary>Which of those are nowhere near anything: crumbs.</summary>
	readonly List<int> _crumbs = new();
	int _edgeAt;
	int _cutAt;
	bool _following;
	/// <summary>Where it started following things.</summary>
	readonly List<Vector3> _started = new();

	readonly List<PolygonMesh> _wholeMeshes = new();
	readonly List<string> _wholeKeys = new();

	void StartLooking()
	{
		var position = _checkPosition[0];
		_grid ??= new DestructionGrid();
		_grid.Map = _compiled;
		var laser = _checkSeeds[0].Count > 0;
		// (A laser's slit leaves no crumbs)
		if ( laser ) _fine = false;
		// (Small cells whatever the size of the blast: what comes loose is often only a cell or two away from what doesn't)
		var cell = laser ? MathF.Max( (_checkRadius[0] * 2f + 240f) / 96f, 6f ) : _fine ? FineCell : (_checkRadius[0] * 0.06f).Clamp( 6f, 8f );
		// (With a laser it's as easy to cut loose something big)
		_grid.Start( Scene.Trace.WithTag( "world" ).WithoutTags( DestructionCompiledMap.NotSolid ), position, cell * (_wide ? 2f : 1f), laser ? (_wide ? 4000 : 1000) : _fine ? FineLook : _wide ? 1000 : FirstLook );
		_cutAt = 0;
		_edges.Clear(); _edgeMesh.Clear(); _edgeFace.Clear(); _crumbs.Clear(); _started.Clear();
		_edgeAt = 0;
		_following = false;
		_lookAt = 0;
		_lookMeshes.Clear();
		_edges.AddRange( _checkSeeds[0] );
		if ( !laser ) foreach ( var go in Scene.FindInPhysics( new Sphere( position, _checkRadius[0] * 1.6f + 8f ) ) )
		{
			var mc = go.GetComponent<MeshComponent>();
			if ( IsMapMesh( mc ) && !_lookMeshes.Contains( mc ) ) _lookMeshes.Add( mc );
		}
		_stage = StageEdges;
	}

	void FindEdges( RealTimeSince timer )
	{
		for ( ; _cutAt + 3 < _laserCuts.Count; _cutAt += 4 )
		{
			if ( timer * 1000f > LookBudgetMs ) return;
			_grid.AddCut( _laserCuts[_cutAt], _laserCuts[_cutAt + 1], _laserCuts[_cutAt + 2], _laserCuts[_cutAt + 3] );
		}

		var faces = new List<int>();
		for ( ; _lookAt < _lookMeshes.Count; _lookAt++ )
		{
			if ( timer * 1000f > LookBudgetMs ) return;
			var mc = _lookMeshes[_lookAt];
			if ( !mc.IsValid() ) continue;
			faces.Clear();
			_index.Near( mc.Mesh, mc.WorldTransform, _checkPosition[0], _checkRadius[0] * 1.6f + 8f, faces );
			foreach ( var f in faces )
			{
				// (For the first look, any small face will do: a slat can be left hanging without having been cut itself)
				if ( !IsLiningShade( ShadeOf( mc.Mesh, f ) ) && !(_fine && _index.Radius( mc.Mesh, f ) <= FineSeed) ) continue;
				_edges.Add( _index.Middle( mc.Mesh, f ) );
				_edgeMesh.Add( _lookAt );
				_edgeFace.Add( f );
			}
		}
		_stage = StageFollow;
	}

	void FollowEdges( RealTimeSince timer )
	{
		var close = _grid.Cell * 8f;
		while ( timer * 1000f < LookBudgetMs )
		{
			if ( !_following )
			{
				if ( _edgeAt >= _edges.Count )
				{
					// Then again with bigger cells, and once more with bigger ones still
					if ( _fine )
					{
						_fine = false;
						_stage = StageNone;
						return;
					}
					SendCrumbs();
					if ( _wide ) NextCheck();
					else
					{
						_wide = true;
						_stage = StageNone;
					}
					return;
				}
				var edge = _edges[_edgeAt];
				_edgeAt++;
				// Crumbs are made of small faces with nothing big right beside them, so the first look only starts from
				// those: from every face of the lining it would go over the whole crater in small cells
				if ( _fine && (_edgeAt > _edgeFace.Count || !MayBeCrumb( _lookMeshes[_edgeMesh[_edgeAt - 1]], _edgeFace[_edgeAt - 1] )) ) continue;
				var cell = _grid.Near( edge );
				if ( cell < 0 )
				{
					// (Not with the smallest cells: a face can be small enough to slip between their rows)
					// Only a small one, with nothing big beside it. The inside of a hole often has nothing solid behind
					// it that this can find - a pit that's deeper than what it's in, a hole through something thinner
					// than the cells - and taking a big piece of that out leaves a hole to look through the world by.
					if ( !_fine && _edgeAt <= _edgeFace.Count && _grid.At( edge ) >= 0 && _grid.Near( edge, true ) < 0
						&& MayBeCrumb( _lookMeshes[_edgeMesh[_edgeAt - 1]], _edgeFace[_edgeAt - 1] ) ) _crumbs.Add( _edgeAt - 1 );
					continue;
				}
				// Been there, and started close by. (From further away it may only have come through a neck.)
				if ( _grid.What( cell ) > 0 && (_fine || _grid.FarEnough > 1000 || StartedNear( edge, close )) ) continue;
				_started.Add( edge );
				_grid.Follow( cell );
				_following = true;
			}
			if ( !_grid.Go( timer, LookBudgetMs ) ) return;
			_following = false;

			if ( !_grid.IsHeld )
			{
				_stage = StageTake;
				return;
			}
			if ( _fine || _grid.Necks.Count == 0 || _checkTries[0] >= MostTries || !SendNecks() ) continue;
			// Look again once they're cut
			_checkTries[0]++;
			_stage = StageNone;
			return;
		}
	}

	readonly List<int> _beside = new();

	/// <summary>
	/// Is this face small, with nothing big of its mesh touching it?
	/// </summary>
	bool MayBeCrumb( MeshComponent mc, int face )
	{
		if ( !mc.IsValid() ) return false;
		var mesh = mc.Mesh;
		var radius = _index.Radius( mesh, face );
		if ( radius < 0f || radius > FineSeed ) return false;
		_beside.Clear();
		_index.Near( mesh, mc.WorldTransform, _index.Middle( mesh, face ), radius + 2.5f, _beside );
		foreach ( var other in _beside )
			if ( _index.Radius( mesh, other ) > FineBeside ) return false;
		return true;
	}

	bool StartedNear( Vector3 edge, float close )
	{
		foreach ( var p in _started )
			if ( (p - edge).Length < close ) return true;
		return false;
	}

	/// <summary>
	/// Cut through the thin spots something hangs on by. False if they're too big for that after all.
	/// </summary>
	bool SendNecks()
	{
		// Boxes around the ones that are together
		var boxes = new List<BBox>();
		var step = new Vector3( 1f, 1f, 1f ) * _grid.Cell;
		foreach ( var cell in _grid.Necks )
		{
			var middle = _grid.Middle( cell );
			var box = new BBox( middle - step * 0.9f, middle + step * 0.9f );
			for ( int i = boxes.Count - 1; i >= 0; i-- )
			{
				if ( !DestructionMath.Overlaps( boxes[i], box ) ) continue;
				box = new BBox( DestructionMath.Min( box.Mins, boxes[i].Mins ), DestructionMath.Max( box.Maxs, boxes[i].Maxs ) );
				boxes.RemoveAt( i );
			}
			boxes.Add( box );
		}
		if ( boxes.Count > 6 ) return false;
		foreach ( var box in boxes )
			if ( box.Size.Length > _grid.Cell * 16f ) return false;

		foreach ( var box in boxes )
		{
			var half = box.Size * 0.5f;
			var u = FrameU( Vector3.Up );
			var v = DestructionMath.Cross( Vector3.Up, u );
			var across = MathF.Abs( u.x ) * half.x + MathF.Abs( u.y ) * half.y;
			var along = MathF.Abs( v.x ) * half.x + MathF.Abs( v.y ) * half.y;
			var outline = $"{Written( -across )},{Written( -along )};{Written( across )},{Written( -along )};{Written( across )},{Written( along )};{Written( -across )},{Written( along )}";
			Send( KindLoose, _nextId++, DestructionMath.V4( box.Center + Vector3.Up * half.z, half.Length * 2f ), DestructionMath.V4( Vector3.Up, half.z * 2f ), 0, outline );
		}
		return true;
	}

	static string Written( float x ) => x.ToString( "0.00", System.Globalization.CultureInfo.InvariantCulture );

	/// <summary>
	/// Send which faces the thing that was just followed is made of. Parts of a compiled map that aren't editable yet
	/// can be in it too: it waits until those have been built.
	/// </summary>
	void SendFree()
	{
		var lowest = _grid.Middle( _grid.Been[0] );
		var highest = lowest;
		foreach ( var cell in _grid.Been )
		{
			var at = _grid.Middle( cell );
			lowest = DestructionMath.Min( lowest, at );
			highest = DestructionMath.Max( highest, at );
		}
		var box = new BBox( lowest, highest );
		var middle = box.Center;
		var reach = box.Size.Length * 0.5f + _grid.Cell;
		if ( !_compiled.Whole( middle, reach, LookBudgetMs, _wholeMeshes, _wholeKeys ) ) return;

		var lines = new List<string>();
		foreach ( var go in Scene.FindInPhysics( new Sphere( middle, reach ) ) )
		{
			var mc = go.GetComponent<MeshComponent>();
			if ( IsMapMesh( mc ) ) AddFree( lines, MeshKey( mc ), mc.Mesh, mc.WorldTransform, middle, reach, lowest, highest );
		}
		for ( int i = 0; i < _wholeMeshes.Count; i++ ) AddFree( lines, _wholeKeys[i], _wholeMeshes[i], Transform.Zero, middle, reach, lowest, highest );

		// What a laser cut out fits its hole exactly, and would only sit there. So it's pushed out: down if the beam was
		// steep, and otherwise away. Not if it's big: that slides or topples by itself.
		var push = _checkWay[0];
		if ( push != Vector3.Zero )
		{
			push = MathF.Abs( push.z ) > 0.7f ? Vector3.Down : push.WithZ( 0f ).Normal;
			var thickness = MathF.Abs( push.x ) * box.Size.x + MathF.Abs( push.y ) * box.Size.y + MathF.Abs( push.z ) * box.Size.z;
			if ( thickness < 72f && lines.Count > 0 )
			{
				Send( KindFree, _nextId++, DestructionMath.V4( middle, reach ), DestructionMath.V4( -push, thickness ), 0, string.Join( "\n", lines ) );
				_stage = StageFollow;
				return;
			}
		}
		SendFaces( lines, middle, reach, 0f );
		_stage = StageFollow;
	}

	/// <summary>
	/// A face's number and where its middle is, so everyone can find it.
	/// </summary>
	string Named( PolygonMesh mesh, int index )
	{
		var middle = _index.Middle( mesh, index );
		return $"{index},{Written( middle.x )},{Written( middle.y )},{Written( middle.z )}";
	}

	void AddFree( List<string> lines, string key, PolygonMesh mesh, Transform tx, Vector3 middle, float reach, Vector3 lowest, Vector3 highest )
	{
		var faces = new List<int>();
		var numbers = new List<string>();
		_index.Near( mesh, tx, middle, reach, faces );
		// (Its faces are the ones in the cells it's made of - all of each face, not only its middle. A big face
		// with its middle next to a loose crumb isn't part of the crumb.)
		var fits = _grid.Cell * 1.75f;
		foreach ( var f in faces )
		{
			if ( _grid.What( _grid.Near( _index.Middle( mesh, f ) ) ) != _grid.Id ) continue;
			var inside = true;
			foreach ( var corner in mesh.GetFaceVertices( mesh.FaceHandleFromIndex( f ) ) )
			{
				var p = mesh.GetVertexPosition( corner );
				if ( p.x < lowest.x - fits || p.y < lowest.y - fits || p.z < lowest.z - fits || p.x > highest.x + fits || p.y > highest.y + fits || p.z > highest.z + fits ) { inside = false; break; }
			}
			if ( inside ) numbers.Add( Named( mesh, f ) );
		}
		if ( numbers.Count > 0 ) lines.Add( $"{key}\t{string.Join( ",", numbers )}" );
	}

	/// <summary>
	/// Clear away crumbs that are nowhere near anything.
	/// </summary>
	void SendCrumbs()
	{
		if ( _crumbs.Count == 0 ) return;
		var lines = new List<string>();
		foreach ( var i in _crumbs )
			if ( _lookMeshes[_edgeMesh[i]].IsValid() ) lines.Add( $"{MeshKey( _lookMeshes[_edgeMesh[i]] )}\t{Named( _lookMeshes[_edgeMesh[i]].Mesh, _edgeFace[i] )}" );
		SendFaces( lines, _checkPosition[0], _checkRadius[0], JustGone );
	}

	/// <summary>In place of a thickness: it doesn't fall, it only goes away.</summary>
	const float JustGone = -1f;

	void SendFaces( List<string> lines, Vector3 middle, float reach, float thickness )
	{
		if ( lines.Count == 0 ) return;
		// It tips over towards where the hole is, because there's room there
		var way = (_checkPosition[0] - middle).WithZ( 0f );
		way = way.Length > 4f ? way.Normal : Vector3.Zero;
		Send( KindFree, _nextId++, DestructionMath.V4( middle, reach ), DestructionMath.V4( way, thickness ), 0, string.Join( "\n", lines ) );
	}

	// What's taken out while cutting a loose piece: polygons with their texture coordinates, material and shade
	bool _collecting;
	readonly List<Vector3[]> _collected = new();
	readonly List<Vector2[]> _collectedCoords = new();
	readonly List<Material> _collectedMaterials = new();
	readonly List<Color32> _collectedShades = new();

	void Collect( Vector3[] poly, Vector2[] coords, Material material, Color32 shade )
	{
		_collected.Add( poly );
		_collectedCoords.Add( coords );
		_collectedMaterials.Add( material );
		_collectedShades.Add( shade );
	}

	void CollectPart( Vector2[] part, Vector3 origin, Vector3 u, Vector3 v, Material material, Vector3[] map, Color32 shade )
	{
		var poly = new Vector3[part.Length];
		var coords = new Vector2[part.Length];
		for ( int k = 0; k < poly.Length; k++ )
		{
			poly[k] = To3D( part[k], origin, u, v );
			if ( map is not null ) coords[k] = MapTexture( map, part[k] );
		}
		Collect( poly, coords, material, shade );
	}

	/// <summary>
	/// Cut an outline out of the map, as deep as it says, and let what was in it fall.
	/// </summary>
	void DropPiece( Vector3 position, Vector3 normal, float reach, float thickness, string outline )
	{
		var u = FrameU( normal );
		var v = DestructionMath.Cross( normal, u );
		var corners = DestructionMath.Split( outline, ';' );
		var points = new Vector3[corners.Length * 2];
		for ( int i = 0; i < corners.Length; i++ )
		{
			var parts = DestructionMath.Split( corners[i], ',' );
			var at = position + u * parts[0].ToFloat() + v * parts[1].ToFloat();
			points[i] = at + normal * 2.1f;
			points[corners.Length + i] = at - normal * (thickness + 2.1f);
		}

		_collected.Clear(); _collectedCoords.Clear(); _collectedMaterials.Clear(); _collectedShades.Clear();
		_collecting = true;
		try
		{
			Carve( DestructionVolume.Create( points, DestructionTopology.Hole( true, points, corners.Length ) ), reach, Shades[1] );
		}
		finally
		{
			_collecting = false;
		}
		FinishCut();
		if ( _collected.Count >= 4 ) SpawnChunk( normal, thickness );
	}

	/// <summary>
	/// Take something that isn't connected to anything out of the map, and let it fall.
	/// </summary>
	void DropFaces( Vector3 way, float thickness, string which )
	{
		_collected.Clear(); _collectedCoords.Clear(); _collectedMaterials.Clear(); _collectedShades.Clear();
		foreach ( var line in DestructionMath.Split( which, '\n' ) )
		{
			var parts = DestructionMath.Split( line, '\t' );
			var mc = FindMesh( parts[0] );
			if ( !IsMapMesh( mc ) ) continue;
			var mesh = mc.Mesh;
			var removed = new HashSet<int>();
			var numbers = DestructionMath.Split( parts[1], ',' );
			for ( int i = 0; i + 3 < numbers.Length; i += 4 )
			{
				var index = _index.Find( mesh, mc.WorldTransform, numbers[i].ToInt(), new Vector3( numbers[i + 1].ToFloat(), numbers[i + 2].ToFloat(), numbers[i + 3].ToFloat() ), removed );
				if ( index < 0 ) continue;
				var face = mesh.FaceHandleFromIndex( index );
				if ( mesh.GetFaceEdges( face ).Length < 3 ) continue;
				var corners = new List<Vector3>();
				foreach ( var vert in mesh.GetFaceVertices( face ) ) corners.Add( DestructionMath.ToWorld( mc.WorldTransform, mesh.GetVertexPosition( vert ) ) );
				Collect( corners.ToArray(), mesh.GetFaceTextureCoords( face ), mesh.GetFaceMaterial( face ), ShadeOf( mesh, index ) );
				removed.Add( index );
			}
			if ( removed.Count == 0 ) continue;

			RememberOriginal( mc );
			foreach ( var index in removed ) _index.Remove( mesh, index );
			RemoveFaces( mesh, removed );
			_dirty.Add( mc );
		}
		FinishCut();
		if ( _collected.Count >= 4 && thickness != JustGone ) SpawnChunk( way, thickness );
	}

	/// <summary>
	/// Make a falling thing of what was collected. If it's got a thickness, it's still in a hole that deep in a wall
	/// facing this way. If not, there's room this way.
	/// </summary>
	void SpawnChunk( Vector3 normal, float thickness )
	{
		var points = new List<Vector3>();
		foreach ( var poly in _collected ) points.AddRange( poly );
		var box = BBox.FromPoints( points );
		var size = box.Size.Length;
		var middle = box.Center;

		var chunk = new PolygonMesh();
		var around = new Vector3[points.Count];
		for ( int i = 0; i < around.Length; i++ ) around[i] = points[i] - middle;
		var h = chunk.AddVertices( around );
		var first = 0;
		for ( int i = 0; i < _collected.Count; i++ )
		{
			var count = _collected[i].Length;
			var uvs = _collectedCoords[i];
			for ( int k = 1; k + 1 < count; k++ )
			{
				var face = chunk.AddFace( h[first], h[first + k], h[first + k + 1] );
				if ( int.Parse( face.ToString() ) < 0 ) continue;
				if ( _collectedMaterials[i] is not null ) chunk.SetFaceMaterial( face, _compiled.Loose( _collectedMaterials[i], middle ) );
				if ( uvs is not null && uvs.Length == count )
				{
					var coords = new List<Vector2>();
					coords.Add( uvs[0] );
					coords.Add( uvs[k] );
					coords.Add( uvs[k + 1] );
					chunk.SetFaceTextureCoords( face, coords );
				}
				if ( IsLiningShade( _collectedShades[i] ) )
					foreach ( var he in chunk.GetFaceEdges( face ) ) chunk.SetVertexColor( he, _collectedShades[i] );
			}
			first += count;
		}
		// (Crumbs aren't worth it)
		if ( _warming || size < 8f || CountFaces( chunk ) < 4 || MathF.Min( box.Size.x, MathF.Min( box.Size.y, box.Size.z ) ) < 0.5f ) return;

		var go = new GameObject( false, "destruction chunk" );
		go.Flags |= GameObjectFlags.NotSaved;
		go.NetworkMode = NetworkMode.Never;
		go.Tags.Add( thickness > 0f ? LooseningTag : ChunkTag );
		go.Tags.Add( DestructionCompiledMap.Fallen );
		go.WorldPosition = middle;
		var part = go.AddComponent<MeshComponent>();
		part.Collision = MeshComponent.CollisionType.Hull;
		part.SmoothingAngle = 0f;
		part.Mesh = chunk;
		var body = go.AddComponent<Rigidbody>();
		// Light for its size: by its volume a slab of wall would weigh more than a car, and stop one dead
		body.MassOverride = (size * 1.2f).Clamp( 5f, 120f );
		go.Enabled = true;

		if ( thickness > 0f )
		{
			// It's still jammed in its hole. First it's pushed out of that, through anything, to whichever side has room -
			// the far one if both do - and only then does it fall.
			var clear = thickness + 6f;
			var ahead = thickness * 0.5f + clear;
			var side = TraceMap( middle, middle - normal * ahead ).Hit && !TraceMap( middle, middle + normal * ahead ).Hit ? 1f : -1f;
			body.Gravity = false;
			body.Velocity = normal * side * PushSpeed;
			body.AngularVelocity = DestructionMath.Cross( Vector3.Up, normal ) * side * 0.6f + Vector3.Random * 0.3f;
			_chunkFree.Add( Time.Now + clear / PushSpeed );
		}
		else
		{
			body.Velocity = normal * 15f;
			body.AngularVelocity = DestructionMath.Cross( Vector3.Up, normal ) * 0.4f + Vector3.Random * 0.2f;
			_chunkFree.Add( 0f );
		}

		_chunks.Add( go );
		_chunkDeath.Add( Time.Now + ChunkLife );
		_chunkSpeed.Add( 0f );
		_chunkSize.Add( size );
		while ( _chunks.Count > MaxChunks ) RemoveChunk( 0 );
	}

	/// <summary>Collides with the map, but not with players or props.</summary>
	const string ChunkTag = "ragdoll";
	/// <summary>Collides with nothing.</summary>
	const string LooseningTag = "noclip";

	void RemoveChunk( int i )
	{
		if ( _chunks[i].IsValid() ) _chunks[i].Destroy();
		_chunks.RemoveAt( i );
		_chunkDeath.RemoveAt( i );
		_chunkSpeed.RemoveAt( i );
		_chunkSize.RemoveAt( i );
		_chunkFree.RemoveAt( i );
	}

	void RemoveChunks()
	{
		while ( _chunks.Count > 0 ) RemoveChunk( 0 );
	}

	/// <summary>
	/// Puff some dust where a chunk lands hard, and clear away old ones.
	/// </summary>
	void UpdateChunks()
	{
		for ( int i = _chunks.Count - 1; i >= 0; i-- )
		{
			if ( !_chunks[i].IsValid() || _chunkDeath[i] < Time.Now )
			{
				RemoveChunk( i );
				continue;
			}
			var body = _chunks[i].GetComponent<Rigidbody>();
			if ( _chunkFree[i] > 0f )
			{
				if ( Time.Now < _chunkFree[i] ) continue;
				_chunkFree[i] = 0f;
				_chunks[i].Tags.Remove( LooseningTag );
				_chunks[i].Tags.Add( ChunkTag );
				body.Gravity = true;
				body.Velocity *= 0.4f;
			}
			var speed = body.Velocity.Length;
			if ( _chunkSpeed[i] - speed > 120f ) SpawnDust( _chunks[i].WorldPosition, Vector3.Up, MathF.Min( _chunkSize[i] * 0.5f, 40f ) );
			_chunkSpeed[i] = speed;
		}
	}

	/// <summary>
	/// A few puffs of the impact dust weapons make on concrete, around a blast.
	/// </summary>
	void SpawnDust( Vector3 position, Vector3 away, float radius )
	{
		if ( _warming ) return;

		var puffs = IsBehind ? 1 : radius > 32f ? 4 : 2;
		for ( int i = 0; i < puffs; i++ )
		{
			var direction = (away + Vector3.Random * 0.6f).Normal;
			var at = position + Vector3.Random.WithZ( 0 ) * radius * 0.4f;
			var go = GameObject.Clone( DustPrefab, new Transform( at, Rotation.LookAt( direction ), MathF.Max( radius / 16f, 1f ) ) );
			if ( go.IsValid() ) go.NetworkMode = NetworkMode.Never;
		}
	}

	const string DustPrefab = "prefabs/surface/default-bullet.prefab";
	/// <summary>
	/// MeshComponent builds its model and collision when it's enabled. Editing the mesh doesn't rebuild it at
	/// runtime, so switch it off and on. The new model takes a few frames to be drawn: meanwhile a stand-in shows
	/// the old one, or everything behind the wall would flash by.
	/// </summary>
	void Refresh( MeshComponent mc )
	{
		var at = _standInFor.IndexOf( mc );
		if ( at >= 0 ) _standInFrames[at] = DestructionCompiledMap.FramesToDraw;
		else if ( !_warming && mc.Enabled && mc.Model is not null )
		{
			var go = new GameObject( true, "destruction stand-in" );
			go.Flags |= GameObjectFlags.NotSaved;
			go.NetworkMode = NetworkMode.Never;
			go.WorldTransform = mc.WorldTransform;
			var renderer = go.AddComponent<ModelRenderer>();
			renderer.Model = mc.Model;
			renderer.Tint = mc.Color;
			_standInFor.Add( mc );
			_standIns.Add( go );
			_standInFrames.Add( DestructionCompiledMap.FramesToDraw );
		}
		mc.Enabled = false;
		mc.Enabled = true;
	}

	readonly List<MeshComponent> _standInFor = new();
	readonly List<GameObject> _standIns = new();
	readonly List<int> _standInFrames = new();

	void UpdateStandIns()
	{
		for ( int i = _standIns.Count - 1; i >= 0; i-- )
		{
			_standInFrames[i]--;
			if ( _standInFrames[i] > 0 && _standInFor[i].IsValid() ) continue;
			if ( _standIns[i].IsValid() ) _standIns[i].Destroy();
			_standIns.RemoveAt( i );
			_standInFor.RemoveAt( i );
			_standInFrames.RemoveAt( i );
		}
	}

	void WakePhysics( Vector3 position, float radius )
	{
		foreach ( var go in Scene.FindInPhysics( new Sphere( position, radius ) ) )
		{
			var body = go.GetComponent<Rigidbody>();
			if ( body.IsValid() && !body.IsProxy ) body.Sleeping = false;
		}
	}
}
