//
// World destruction for the sandbox gamemode.
//
// Explosions, the Destruction toolgun mode, car crashes and bullets punch holes in the map's editor meshes
// (MeshComponent). Terrain is left alone: it's a heightmap, far too coarse here (39 units a sample) to dig into.
// Map meshes are open shells - faces nobody can see were deleted - so they can't be cut as solids one by one.
// Instead every hole does two things:
//
//  1. Cut: every map face the hole's volume reaches has the volume cut out of it (see Cutting). What's left
//     is the surface with a hole in it - and anything layered behind it, or an older hole's lining, cut too.
//  2. Line: the inside of the hole is added to the map mesh. A bullet hole's is a cone or a tube. A blast's is
//     its shape turned inside out, kept only where it's inside the world's solid volume. The map as a whole is
//     close to watertight even though its pieces aren't, so "inside" is answered with physics traces against
//     it (see DestructionInsideTest). A blast that goes through a thin wall or floor gets no lining - just a hole.
//
// Networking:
//  - The host decides every hole and sends everyone the same small message (position, size, seed). Every
//    machine cuts and lines the map's meshes itself, with the same maths and the same traces of the same
//    world, so they all match. Nothing is network spawned.
//  - Players who join later get the cut map meshes in the scene snapshot, so they need nothing extra.
//  - A map cleanup: the host sends everyone each map mesh as it was.
//
// This is a .csx script, which s&box runs with its own script compiler. It doesn't support everything C# does,
// which is why the code below avoids: GameObjectSystem<T>, generics over its own types, tuples, static fields
// that change, static properties, LINQ Select, and arrays or lists of mesh handles.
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
	/// How long we're allowed to spend applying queued blasts each frame, in milliseconds. A blast that's
	/// started always finishes, so this only spreads out several blasts arriving at once.
	/// </summary>
	const float FrameBudgetMs = 8f;

	/// <summary>
	/// Every scene's system. There can be more than one - loading a mounted map (a Source map, say) builds it
	/// in a scene of its own first - so the current one is looked up by scene. (Scripts can't use
	/// GetSystem&lt;T&gt; on their own types, or have static fields that change.)
	/// </summary>
	static readonly List<GameObjectSystem> _systems = new();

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
	//  - blast: A = (position, radius)
	//  - bullet hole: A = (position on the surface, radius), B = (surface normal, pit depth, or minus the
	//    thickness of the skin it goes through)
	const int KindBlast = 0;
	const int KindHole = 1;
	readonly Queue<int> _pendingKinds = new();
	readonly Queue<int> _pendingIds = new();
	readonly Queue<Vector4> _pendingA = new();
	readonly Queue<Vector4> _pendingB = new();
	readonly Queue<int> _pendingSeeds = new();
	int _nextId = 1;

	/// <summary>
	/// Turns pieces of a compiled map back into editable meshes as they're hit. Does nothing on other maps.
	/// </summary>
	DestructionCompiledMap _compiled;
	int _applied;

	/// <summary>
	/// Host: each map mesh as it was before its first cut, so a cleanup can put it back.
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
		_compiled = new DestructionCompiledMap( scene );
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
		Log.Info( $"WorldDestruction: {(enabled ? "on" : "off")}" );
		if ( enabled && system._compiled.Count == 0 && !system.Scene.GetAllComponents<MeshComponent>().Any( mc => mc.Tags.Has( "world" ) ) )
			Log.Warning( "WorldDestruction: this map has nothing that can be destroyed" );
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
		if ( _joined.Count == 0 || _pendingIds.Count > 0 ) return;

		foreach ( var channel in _joined )
		{
			if ( channel is null || !channel.IsActive ) continue;
			using ( Rpc.FilterInclude( channel ) )
			{
				// Even the ones without a hole: the snapshot has their originals hidden already
				MakePieces( _compiled.PieceNames() );
				foreach ( var entry in _originals )
					if ( entry.Key.IsValid() ) SetMesh( MeshKey( entry.Key ), Json.Serialize( entry.Key.Mesh ) );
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

		Send( KindBlast, system._nextId++, new Vector4( position, radius.Clamp( MinRadius, MaxRadius ) ), Vector4.Zero, Game.Random.Int( 1, int.MaxValue - 1 ) );
	}

	[Rpc.Broadcast( NetFlags.HostOnly )]
	static void Send( int kind, int id, Vector4 a, Vector4 b, int seed )
	{
		var system = GetCurrent();
		if ( system is null ) return;

		system._pendingKinds.Enqueue( kind );
		system._pendingIds.Enqueue( id );
		system._pendingA.Enqueue( a );
		system._pendingB.Enqueue( b );
		system._pendingSeeds.Enqueue( seed );
	}

	void Global.IExplosionEvents.OnExploded( ExplosionEvent e, GameObject explosion )
	{
		RequestBlast( e.Position, e.Radius * ExplosionRadiusScale );
	}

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
		_pendingKinds.Clear();
		_pendingIds.Clear();
		_pendingA.Clear();
		_pendingB.Clear();
		_pendingSeeds.Clear();

		if ( !Networking.IsHost ) return;

		foreach ( var entry in _originals )
		{
			if ( entry.Key.IsValid() && !IsPiece( entry.Key ) ) SetMesh( MeshKey( entry.Key ), entry.Value );
		}
		RestoreCompiled();
		_originals.Clear();
		_baseFaces.Clear();
		_holePosition.Clear(); _holeNormal.Clear(); _holeRadius.Clear(); _holeDepth.Clear(); _holeThickness.Clear(); _holeSeed.Clear();
	}

	/// <summary>
	/// Replace a map mesh: with the map's own for a cleanup, or the host's for someone who just joined.
	/// </summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	static void SetMesh( string key, string json )
	{
		var system = GetCurrent();
		if ( system is null ) return;

		if ( key.StartsWith( DestructionCompiledMap.PieceName ) )
		{
			var piece = system._compiled.Piece( key );
			if ( piece is null ) return;
			piece.Mesh = Json.Deserialize<PolygonMesh>( json );
			Refresh( piece );
			return;
		}

		// (Scripts can't look objects up by id, so search.)
		foreach ( var mc in system.Scene.GetAllComponents<MeshComponent>() )
		{
			if ( mc.GameObject.Id.ToString() != key ) continue;
			mc.Mesh = Json.Deserialize<PolygonMesh>( json );
			Refresh( mc );
			return;
		}
	}

	/// <summary>
	/// Have the same pieces of a compiled map as the host, for someone who just joined.
	/// </summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	static void MakePieces( string names ) => GetCurrent()?._compiled.MakePieces( names );

	/// <summary>
	/// Put a compiled map back to its original models, on every machine.
	/// </summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	static void RestoreCompiled() => GetCurrent()?._compiled.Restore();

	static bool IsPiece( MeshComponent mc ) => mc.GameObject.Name.StartsWith( DestructionCompiledMap.PieceName );

	/// <summary>
	/// What a map mesh is called on every machine: its object's id, or a compiled map's piece's name.
	/// </summary>
	static string MeshKey( MeshComponent mc ) => IsPiece( mc ) ? mc.GameObject.Name : mc.GameObject.Id.ToString();

	/// <summary>
	/// Debugging: every machine logs a summary of the world's meshes. The numbers should match between host
	/// and clients. (Scripts can't declare console commands, so call it from code.)
	/// </summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	public static void LogWorldChecksum( string label )
	{
		var system = GetCurrent();
		if ( system is null ) return;

		long map = 0;
		var meshes = 0;
		foreach ( var mc in system.Scene.GetAllComponents<MeshComponent>() )
		{
			if ( !mc.IsValid() || mc.Mesh is null || !mc.Tags.Has( "world" ) ) continue;
			map += CountFaces( mc.Mesh ) * 31 + CountVertices( mc.Mesh );
			meshes++;
		}
		Log.Info( $"WorldDestruction: [{label}] map checksum {map} over {meshes} meshes, {system._applied} holes applied here" );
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

		if ( Networking.IsHost && !Scene.IsEditor )
		{
			// Never let these stop the queue below
			try
			{
				WatchBulletImpacts();
				if ( _enabled ) WatchCars();
				else _carVelocity.Clear();
			}
			catch ( Exception e )
			{
				Log.Warning( $"WorldDestruction: watching for impacts failed: {e.Message}" );
			}
		}

		UpdateDebris();
		if ( Networking.IsHost ) SyncJoined();
		if ( _pendingIds.Count == 0 ) return;

		RealTimeSince started = 0;
		while ( _pendingIds.Count > 0 && started * 1000f < FrameBudgetMs )
		{
			// On a compiled map, rebuilding the pieces around a hole can take as long as the hole. Then the hole
			// waits a frame.
			if ( PrepareNext() ) break;

			var kind = _pendingKinds.Dequeue();
			var id = _pendingIds.Dequeue();
			var a = _pendingA.Dequeue();
			var b = _pendingB.Dequeue();
			var seed = _pendingSeeds.Dequeue();

			try
			{
				if ( kind == KindHole ) PunchHole( new Vector3( a.x, a.y, a.z ), a.w, new Vector3( b.x, b.y, b.z ), b.w, seed );
				else Apply( id, new Vector3( a.x, a.y, a.z ), a.w, seed );
				_applied++;
			}
			catch ( Exception e )
			{
				Log.Warning( $"WorldDestruction: {(kind == KindHole ? "bullet hole" : "blast")} {id} failed: {e.Message}" );
			}
		}
	}

	/// <summary>
	/// Make the map around the next queued hole editable. True if there was anything to do.
	/// </summary>
	bool PrepareNext()
	{
		var a = _pendingA.Peek();
		var b = _pendingB.Peek();
		var position = new Vector3( a.x, a.y, a.z );
		if ( _pendingKinds.Peek() == KindBlast ) return _compiled.Prepare( position, a.w * 1.7f + 1f, FrameBudgetMs );
		return _compiled.Prepare( position - new Vector3( b.x, b.y, b.z ) * MathF.Abs( b.w ) * 0.5f, a.w * 1.2f + MathF.Abs( b.w ) * 0.5f + 2f, FrameBudgetMs );
	}

	/// <summary>
	/// Scripts are compiled the first time each method runs, which made the first hole hitch for most of a
	/// second. So while the map's loading in, punch a bullet hole and blow a crater into a box of our own far
	/// below the map, then throw it away.
	/// </summary>
	void WarmUp()
	{
		foreach ( var terrain in Scene.GetAllComponents<Terrain>() )
			terrain.GameObject.Tags.Add( DestructionInsideTest.GroundTag );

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
			PunchHole( top, ChipRadius, Vector3.Up, ChipDepth, 1 );
			PunchHole( top + Vector3.Forward * 16f, PunctureRadius, Vector3.Up, -4f, 2 );
			Apply( 0, top + Vector3.Left * 16f, 16f, 3 );
			MaterialAt( mc, top, 8f );
		}
		catch ( Exception e )
		{
			Log.Warning( $"WorldDestruction: warm-up failed: {e.Message}" );
		}
		_warming = false;

		if ( mc is not null )
		{
			_originals.Remove( mc );
			_indexSlots.Remove( mc );
		}
		if ( scratch.IsValid() ) scratch.Destroy();
	}

	bool _warming;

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

	void Apply( int id, Vector3 position, float radius, int seed )
	{
		RealTimeSince timer = 0;

		var rng = new Random( seed );
		var shape = DestructionBlastShape.Create( radius, rng );
		var rotation = Rotation.From( rng.NextSingle() * 360f, rng.NextSingle() * 360f, rng.NextSingle() * 360f );
		var cutterWorld = new Transform( position, rotation );
		var reach = shape.OuterRadius + 1f;

		_compiled.Prepare( position, reach + radius * 0.5f );

		// Anything here to cut? That's also the mesh the lining goes in if nothing better turns up.
		var fallback = FirstMapMesh( position, reach );
		if ( fallback is null )
		{
			Log.Info( $"WorldDestruction: blast {id} at {position} touched nothing" );
			return;
		}

		// 1. Plan the lining: which corners of the blast shape are inside the world, and where its edges meet
		// the surface. Asked before cutting - the hole would let the traces through. Every machine asks the
		// same world the same questions, so they all get the same answer.
		var test = new DestructionInsideTest { Scene = Scene, Compiled = _compiled, RayLength = MathF.Max( radius * 3f, 96f ) };
		_compiled.LookAround( position, reach );
		var inside = new bool[shape.Points.Length];
		var anyInside = false;
		var away = Vector3.Zero;
		for ( int i = 0; i < inside.Length; i++ )
		{
			var corner = cutterWorld.PointToWorld( shape.Points[i] );
			inside[i] = test.IsInside( corner );
			anyInside |= inside[i];
			if ( !inside[i] ) away += corner - position;
		}
		var crater = anyInside ? DestructionCrater.Plan( shape, cutterWorld, inside, test ) : null;

		// The lining goes in the mesh most of its rim cut through, in that mesh's material
		var target = fallback;
		Material material = null;
		var surfaceMesh = crater is null ? null : crater.SurfaceMesh();
		if ( IsMapMesh( surfaceMesh ) )
		{
			target = surfaceMesh;
			material = MaterialAt( target, crater.SurfacePoint(), 16f );
		}
		if ( material is null )
		{
			var near = test.NearestSurface( position, radius * 1.5f );
			var mc = near.Hit ? near.GameObject?.GetComponent<MeshComponent>() : null;
			if ( IsMapMesh( mc ) ) material = MaterialAt( mc, near.HitPosition, 16f );
		}
		var planMs = timer * 1000f;

		// 2. Cut the hole out of everything it reaches
		var touched = new List<MeshComponent>();
		CutVolume( shape.WorldPlanes( cutterWorld ), position, reach, radius, touched );
		var cutMs = timer * 1000f;

		// 3. Line it wherever it went into something solid
		var liningFaces = 0;
		if ( crater is not null && crater.Faces.Count > 0 )
		{
			liningFaces = AddCraterLining( target, crater, cutterWorld, material );
			if ( !touched.Contains( target ) ) touched.Add( target );
		}

		foreach ( var mc in touched ) Refresh( mc );
		var builtMs = timer * 1000f;

		WakePhysics( position, radius * 2f );
		if ( touched.Count > 0 )
		{
			away = away.Length > 0.01f ? away.Normal : Vector3.Up;
			SpawnDebris( position + away * radius * 0.5f, away, material, (int)MathX.Remap( radius, 8f, 64f, 4f, 14f ), MathX.Remap( radius, 8f, 64f, 2f, 6f ), MathX.Remap( radius, 8f, 64f, 150f, 450f ) );
			SpawnDust( position + away * radius * 0.3f, away, radius );
		}

		var checksum = 0;
		foreach ( var mc in touched ) checksum += CountFaces( mc.Mesh ) * 31 + CountVertices( mc.Mesh );
		Log.Info( $"WorldDestruction: blast {id} at {position} r={radius:0}: cut {touched.Count} meshes (checksum {checksum}), lining {liningFaces} faces" );
		LastTimings = $"blast r={radius:0}: plan {planMs:0.0}ms, cut {cutMs - planMs:0.0}ms ({touched.Count} meshes), lining and rebuild {builtMs - cutMs:0.0}ms";
	}

	/// <summary>
	/// The map mesh in reach whose object id sorts first - the same one on every machine - or null.
	/// </summary>
	MeshComponent FirstMapMesh( Vector3 position, float reach )
	{
		MeshComponent first = null;
		foreach ( var go in Scene.FindInPhysics( new Sphere( position, reach ) ) )
		{
			var mc = go.GetComponent<MeshComponent>();
			if ( !IsMapMesh( mc ) ) continue;
			if ( first is null || string.CompareOrdinal( MeshKey( mc ), MeshKey( first ) ) < 0 ) first = mc;
		}
		return first;
	}

	static bool IsMapMesh( MeshComponent mc ) => mc.IsValid() && mc.Enabled && mc.Mesh is not null && mc.Tags.Has( "world" );
	//
	// Bullet holes
	//
	// Each bullet makes its own small hole: an octagon a few units across, as a shallow cone-shaped pit in
	// anything solid or a straight tube through a thin skin. It's cut like everything else (see Cutting below),
	// then lined - the pit's cone, or the tube's sides where there's surface next to them.
	//
	// It's plain arithmetic and traces of an identical world, so every machine makes the same hole, and it goes
	// into the map mesh itself, so players who join later get it in the scene snapshot.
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
	/// What's behind a one-sided wall with a room on the other side is treated as a skin this thick.
	/// </summary>
	public const float ShellThickness = 4f;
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

	/// <summary>
	/// Hole linings are a little darker than the surface, which reads as depth.
	/// </summary>
	static readonly Color32[] HoleShade = { new Color( 0.35f, 0.33f, 0.31f ).ToColor32() };

	readonly List<GameObject> _watched = new();
	readonly HashSet<GameObject> _seenImpacts = new();
	RealTimeSince _watchListAge = 999f;

	// Weapons have no event for hitting the world, but every hit leaves the surface's impact effect parented to
	// what it hit, named after the surface ("metal_bullet-decal", "default-bullet-decal" for concrete and brick).
	// The host sees everyone's shots that way, so it watches the map's meshes for new ones.
	void WatchBulletImpacts()
	{
		if ( _holeSecond > 1f ) { _holeSecond = 0; _holesThisSecond = 0; }

		if ( _watchListAge > 5f )
		{
			_watchListAge = 0;
			_watched.Clear();
			foreach ( var mc in Scene.GetAllComponents<MeshComponent>() )
				if ( mc.Tags.Has( "world" ) && !mc.HideInGame ) _watched.Add( mc.GameObject );
			_watched.AddRange( _compiled.CollisionObjects() );
			_seenImpacts.RemoveWhere( go => !go.IsValid() );
		}

		foreach ( var go in _watched )
		{
			if ( !go.IsValid() || go.Children.Count == 0 ) continue;
			foreach ( var child in go.Children )
			{
				var name = child.Name;
				if ( !name.EndsWith( "bullet-decal" ) || !_seenImpacts.Add( child ) ) continue;

				// Still marked as seen while it's off, so turning it on doesn't count old hits. The decal faces
				// into the surface.
				var surface = name.Substring( 0, name.IndexOf( "bullet" ) );
				if ( _enabled ) RequestBulletHole( child.WorldPosition, -child.WorldRotation.Forward, surface );
			}
		}
	}

	/// <summary>
	/// Host: a bullet hit the map here. Work out the hole and send it to everyone.
	/// </summary>
	public void RequestBulletHole( Vector3 position, Vector3 normal, string surface )
	{
		if ( _holesThisSecond >= MaxHolesPerSecond ) return;
		foreach ( var recent in _recentHoles )
			if ( recent.Distance( position ) < 0.5f ) return;

		normal = normal.Normal;
		var thin = surface.StartsWith( "metal" ) || surface.StartsWith( "wood" ) || surface.StartsWith( "plastic" ) || surface.StartsWith( "glass" );

		// Inside a hole already made?
		for ( int i = _holePosition.Count - 1; i >= 0; i-- )
		{
			var offset = position - _holePosition[i];
			var along = Vector3.Dot( offset, _holeNormal[i] );
			var across = (offset - _holeNormal[i] * along).Length;
			// Impact decals can sit a couple of units off the surface, hence the room in front. A hit just
			// beside a chip still counts towards it, so sustained fire chews one hole rather than many.
			if ( across > _holeRadius[i] * 1.4f || along > 3f || along < -MathF.Abs( _holeDepth[i] ) - 1.5f ) continue;

			// Through already: the bullet went through. A pit: dig it deeper and a little wider, and through
			// once it reaches the back. (Same centre and shape, so the bigger hole always covers the old one.)
			if ( _holeDepth[i] < 0f ) return;

			// Pits stop at a sensible depth - the ground counts as endlessly solid - and only widen after that
			var deeper = _holeDepth[i] + (thin ? PunctureDepth : ChipDeepening);
			var wider = MathF.Min( _holeRadius[i] + 0.5f, thin ? PunctureRadius * 1.5f : MaxChipRadius );
			if ( deeper >= _holeThickness[i] ) deeper = -_holeThickness[i];
			else deeper = MathF.Min( deeper, MaxPitDepth );
			if ( deeper == _holeDepth[i] && wider == _holeRadius[i] ) return;
			_holeDepth[i] = deeper;
			_holeRadius[i] = wider;

			_holesThisSecond++;
			Send( KindHole, _nextId++, new Vector4( _holePosition[i], _holeRadius[i] ), new Vector4( _holeNormal[i], _holeDepth[i] ), _holeSeed[i] );
			return;
		}

		// Impact decals sit a little off the surface. Put the hole on the surface itself, or its rim and lining
		// end up floating in front of the wall.
		var hit = Scene.Trace.Ray( position + normal * 3f, position - normal * 6f ).WithTag( "world" ).WithoutTags( DestructionCompiledMap.NotSolid ).Run();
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

		// A negative depth means "through a skin this thick"
		float radius, depth;
		if ( thin )
		{
			radius = PunctureRadius;
			depth = thickness <= PunctureThrough ? -thickness : PunctureDepth;
		}
		else
		{
			radius = ChipRadius;
			depth = thickness <= ShellThickness ? -thickness : MathF.Min( ChipDepth, thickness * 0.5f );
		}

		_holesThisSecond++;
		_recentHoles.Add( position );
		if ( _recentHoles.Count > 32 ) _recentHoles.RemoveAt( 0 );

		var seed = Game.Random.Int( 1, int.MaxValue - 1 );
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

		Send( KindHole, _nextId++, new Vector4( position, radius ), new Vector4( normal, depth ), seed );
	}

	/// <summary>
	/// Host: how thick what was hit is.
	/// <list type="bullet">
	/// <item>Ground with nothing under it: solid. Only for floors: the cavity behind a building's facade has
	/// nothing under it either, and isn't ground.</item>
	/// <item>Something with a far side close behind (a wall slab, a block): that thick.</item>
	/// <item>Anything else - a building's outer wall, with a room behind that has no inside faces - is a skin.</item>
	/// </list>
	/// Traces only hit the front of faces, so the far side is found by tracing back towards the surface
	/// from behind it.
	/// </summary>
	float MeasureThickness( Vector3 position, Vector3 normal )
	{
		var test = new DestructionInsideTest { Scene = Scene, RayLength = 96f };
		if ( normal.z > 0.5f && test.IsUnderground( position - normal * 2f ) ) return Solid;

		var reach = DestructionInsideTest.MaxSolidThickness;
		var back = Scene.Trace.Ray( position - normal * reach, position - normal * 0.5f ).WithAnyTags( "world", DestructionInsideTest.GroundTag ).WithoutTags( DestructionCompiledMap.NotSolid ).Run();
		return back.Hit ? MathF.Max( reach - back.Distance, 1f ) : ShellThickness;
	}

	/// <summary>
	/// Punch a bullet hole. <paramref name="depth"/> is how deep a pit to make, or when negative, the thickness
	/// of the skin to go through.
	/// </summary>
	void PunchHole( Vector3 position, float radius, Vector3 normal, float depth, int seed )
	{
		RealTimeSince timer = 0;
		var through = depth < 0f;
		depth = MathF.Abs( depth );

		// The surface's plane, and coordinates in it
		var n = normal.Normal;
		var u = FrameU( n );
		var v = Vector3.Cross( n, u );
		var origin = n * Vector3.Dot( n, position );

		// The hole: a slightly squashed octagon, turned at random
		var rng = new Random( seed );
		var spin = rng.NextSingle() * MathF.Tau;
		var stretch = 0.85f + rng.NextSingle() * 0.3f;
		var centre = To2D( position, origin, u, v );
		var hole = new Vector2[HoleSides];
		for ( int i = 0; i < HoleSides; i++ )
		{
			var a = spin + MathF.Tau * i / HoleSides;
			hole[i] = centre + new Vector2( MathF.Cos( a ) * radius * stretch, MathF.Sin( a ) * radius / stretch );
		}

		// The mesh that gets the lining: whatever's at the centre, down to the bottom of the pit this may be
		// digging deeper. If even that's gone, whichever map mesh nearby sorts first, so every machine picks
		// the same one. Asked before cutting.
		_compiled.Prepare( position - n * depth * 0.5f, radius * 1.2f + depth * 0.5f + 2f );
		var hit = Scene.Trace.Ray( position + n * 2f, position - n * (depth + 2f) ).WithTag( "world" ).WithoutTags( DestructionCompiledMap.NotSolid ).Run();
		var target = hit.Hit ? hit.GameObject?.GetComponent<MeshComponent>() : null;
		if ( !IsMapMesh( target ) ) target = FirstMapMesh( position - n * depth * 0.5f, radius + depth * 0.5f + 2f );
		if ( target is null ) return;
		var material = MaterialAt( target, position, radius + 2f );

		// Which edges of the rim have surface just outside them. The rest open onto an older hole or past the
		// surface's edge, and a tube gets no side there.
		var lined = new bool[HoleSides];
		for ( int i = 0; i < HoleSides; i++ )
		{
			var mid = (hole[i] + hole[(i + 1) % HoleSides]) * 0.5f;
			var probe = To3D( mid + (mid - centre).Normal * 0.4f, origin, u, v );
			lined[i] = Scene.Trace.Ray( probe + n * 0.5f, probe - n * 0.5f ).WithTag( "world" ).WithoutTags( DestructionCompiledMap.NotSolid ).Run().Hit;
		}

		var planMs = timer * 1000f;
		var touched = new List<MeshComponent>();
		var reach = new Vector2( radius * 1.2f, depth * 0.5f + 0.1f ).Length + 0.5f;
		CutVolume( HoleVolume( hole, centre, origin, u, v, n, through, depth ), position - n * depth * 0.5f, reach, radius, touched );
		var cutMs = timer * 1000f;

		AddHoleLining( target, hole, lined, centre, origin, u, v, n, through, depth, material );
		if ( !touched.Contains( target ) ) touched.Add( target );
		var liningMs = timer * 1000f;

		foreach ( var mc in touched ) Refresh( mc );
		var builtMs = timer * 1000f;
		WakePhysics( position, radius * 4f + depth );

		// Chips knock out a few crumbs; punctures through metal and the like don't
		if ( radius >= ChipRadius ) SpawnDebris( position + n * 1.5f, n, material, Game.Random.Int( 1, 3 ), 1.2f, 120f );

		LastTimings = $"bullet hole r={radius:0.0} {(through ? "through" : "pit")} {depth:0.0}: {touched.Count} meshes, {timer * 1000f:0.0} ms (plan {planMs:0.0}, cut {cutMs - planMs:0.0}, lining {liningMs - cutMs:0.0}, rebuild {builtMs - liningMs:0.0}) faces near {_statCandidates}, tested {_statTested}, cut {_statCut} into {_statPieces}";
		_statCandidates = _statTested = _statCut = _statPieces = 0;
	}

	/// <summary>
	/// A bullet hole as a volume to cut: a prism through the skin, or the cone of a pit - exactly the shape
	/// its lining has, so the lining lies on its surface.
	/// </summary>
	static Vector4[] HoleVolume( Vector2[] hole, Vector2 centre, Vector3 origin, Vector3 u, Vector3 v, Vector3 n, bool through, float depth )
	{
		var planes = new List<Vector4>();
		var axis = To3D( centre, origin, u, v );
		var surface = Vector3.Dot( n, axis );

		// Inside either shape, to tell which way each side faces
		var middle = axis - n * depth * 0.6f;

		// A little in front of the surface, so the surface itself is cut
		planes.Add( new Vector4( n, surface + 0.05f ) );
		if ( through ) planes.Add( new Vector4( -n, -(surface - depth - 0.05f) ) );

		for ( int i = 0; i < hole.Length; i++ )
		{
			var a = To3D( hole[i], origin, u, v );
			var b = To3D( hole[(i + 1) % hole.Length], origin, u, v );
			if ( through )
			{
				planes.Add( PlaneThrough( a, b, a - n, middle ) );
				continue;
			}

			// The pit's rim, a ring part way down and in, and the bottom - as AddHoleLining builds it
			var ai = axis + (a - axis) * 0.55f - n * depth * 0.75f;
			var bi = axis + (b - axis) * 0.55f - n * depth * 0.75f;
			planes.Add( PlaneThrough( a, b, ai, middle ) );
			planes.Add( PlaneThrough( ai, bi, axis - n * depth, middle ) );
		}
		return planes.ToArray();
	}

	/// <summary>
	/// The plane through three points, as a normal and distance, facing away from a point inside.
	/// </summary>
	static Vector4 PlaneThrough( Vector3 a, Vector3 b, Vector3 c, Vector3 inside )
	{
		var normal = Vector3.Cross( b - a, c - a ).Normal;
		if ( Vector3.Dot( normal, inside - a ) > 0f ) normal = -normal;
		return new Vector4( normal, Vector3.Dot( normal, a ) );
	}

	static Vector2 To2D( Vector3 p, Vector3 origin, Vector3 u, Vector3 v ) => new Vector2( Vector3.Dot( p - origin, u ), Vector3.Dot( p - origin, v ) );
	static Vector3 To3D( Vector2 p, Vector3 origin, Vector3 u, Vector3 v ) => origin + u * p.x + v * p.y;

	/// <summary>
	/// The first axis of a plane's coordinates. The second is cross(normal, this), which makes polygons that
	/// face along the normal counter-clockwise.
	/// </summary>
	static Vector3 FrameU( Vector3 n ) => Vector3.Cross( n, MathF.Abs( n.z ) < 0.9f ? Vector3.Up : Vector3.Forward ).Normal;

	//
	// Cutting
	//
	// Every hole - a bullet's, a blast's, a car's - is a convex volume, given as the planes around it: each a
	// normal facing out and a distance, inside being normal · x <= distance. Each map face it reaches has the
	// volume's cross-section in that face's own plane cut out of it, in 2D (DestructionPolygon), and goes back
	// as convex pieces. That's the same for the surface that was hit, a wall layered behind it, and the lining
	// of an older hole at whatever angle - so holes join where they overlap, and nothing is left poking into a
	// newer hole. The engine's own boolean isn't used: it merges a wall's faces into one big polygon, and gets
	// slower and less reliable with every hole in it.
	//
	// Pieces near a hole are kept to a grid, so a hole only ever touches a few small pieces however many holes
	// are around it.
	//

	/// <summary>
	/// Cut a convex volume out of every map mesh it reaches. <paramref name="reach"/> is a sphere around
	/// <paramref name="centre"/> it fits in, <paramref name="size"/> roughly how big it is. Meshes that changed
	/// are added to <paramref name="touched"/>, still to be rebuilt.
	/// </summary>
	int _statCandidates, _statTested, _statCut, _statPieces;

	void CutVolume( Vector4[] planes, Vector3 centre, float reach, float size, List<MeshComponent> touched )
	{
		var meshes = new List<MeshComponent>();
		foreach ( var go in Scene.FindInPhysics( new Sphere( centre, reach + 0.5f ) ) )
		{
			var mc = go.GetComponent<MeshComponent>();
			if ( IsMapMesh( mc ) && !meshes.Contains( mc ) ) meshes.Add( mc );
		}

		// Bigger holes keep bigger pieces
		var cell = size <= 12f ? CellSize : size <= 40f ? CellSize * 2f : size <= 80f ? CellSize * 4f : CellSize * 8f;

		var faces = new List<int>();
		foreach ( var mc in meshes )
		{
			faces.Clear();
			FacesNear( mc, centre, reach, faces );
			_statCandidates += faces.Count;
			if ( faces.Count > 0 && CutMeshVolume( mc, planes, faces, cell ) && !touched.Contains( mc ) ) touched.Add( mc );
		}
	}

	/// <summary>
	/// Cut the volume out of these faces of a mesh. False if none of them reached into it.
	/// </summary>
	bool CutMeshVolume( MeshComponent mc, Vector4[] planes, List<int> faces, float cell )
	{
		var mesh = mc.Mesh;
		var tx = mc.WorldTransform;

		// What goes back in: each piece with its plane (origin, u and v, in threes), material and texture mapping
		var pieces = new List<Vector2[]>();
		var frames = new List<Vector3>();
		var materials = new List<Material>();
		var maps = new List<Vector3[]>();
		var removed = new List<int>();

		var corners = new List<Vector3>();
		var tris = new List<Vector3>();
		var subjects = new List<Vector2[]>();
		var subjectFrames = new List<Vector3>();
		var subjectMaps = new List<Vector3[]>();
		var sections = new List<Vector2[]>();
		var crossing = new List<Vector4>();
		var normals = new Vector3[planes.Length];
		for ( int i = 0; i < planes.Length; i++ ) normals[i] = new Vector3( planes[i].x, planes[i].y, planes[i].z );

		foreach ( var index in faces )
		{
			// The engine drops faces it finds degenerate when it tidies a mesh, without saying which, so the
			// index can still list one. A removed face has no edges (and reading its corners would throw).
			var face = mesh.FaceHandleFromIndex( index );
			if ( mesh.GetFaceEdges( face ).Length < 3 )
			{
				ForgetFace( mc, index );
				continue;
			}
			var verts = mesh.GetFaceVertices( face );

			corners.Clear();
			foreach ( var vert in verts ) corners.Add( tx.PointToWorld( mesh.GetVertexPosition( vert ) ) );
			var where = Classify( planes, normals, corners, crossing );
			if ( where < 0 ) continue;
			_statTested++;

			// Wholly inside: an older lining this hole swallows, say. Just goes.
			if ( where > 0 )
			{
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
				if ( MathF.Abs( Vector3.Dot( c - corners[0], normal ) ) > 0.05f ) { flat = false; break; }
			}
			var uvs = mesh.GetFaceTextureCoords( face );

			// What's clipped: the face itself if it's flat and convex. Otherwise its triangles - in the face's
			// plane when it's flat, each in its own when it isn't.
			subjects.Clear();
			subjectFrames.Clear();
			subjectMaps.Clear();
			if ( flat && IsConvexFace( corners, normal ) )
			{
				AddSubject( corners.ToArray(), normal, corners, uvs, subjects, subjectFrames, subjectMaps );
			}
			else
			{
				tris.Clear();
				mesh.AppendFaceVertices( face, tx, tris );
				for ( int i = 0; i + 2 < tris.Count; i += 3 )
				{
					var tri = new Vector3[] { tris[i], tris[i + 1], tris[i + 2] };
					var tn = Vector3.Cross( tri[1] - tri[0], tri[2] - tri[0] );
					if ( tn.Length < 0.0001f ) continue;
					if ( Vector3.Dot( tn, normal ) < 0f ) tn = -tn;
					AddSubject( tri, flat ? normal : tn.Normal, corners, uvs, subjects, subjectFrames, subjectMaps );
				}
			}

			// Where the volume crosses each
			sections.Clear();
			var hit = false;
			for ( int s = 0; s < subjects.Count; s++ )
			{
				var poly = subjects[s];
				var section = CrossSection( crossing, subjectFrames[s * 3], subjectFrames[s * 3 + 1], subjectFrames[s * 3 + 2], DestructionPolygon.Min( poly ) - 1f, DestructionPolygon.Max( poly ) + 1f );
				if ( section.Length < 3 || DestructionPolygon.Area2( section ) < DestructionPolygon.MinArea || !DestructionPolygon.Overlaps( poly, section ) ) section = null;
				sections.Add( section );
				hit |= section is not null;
			}
			if ( !hit ) continue;

			var material = mesh.GetFaceMaterial( face );
			for ( int s = 0; s < subjects.Count; s++ )
			{
				var cut = new List<Vector2[]>();
				if ( sections[s] is null ) cut.Add( subjects[s] );
				else CutSubject( subjects[s], sections[s], cell, cut );

				foreach ( var piece in cut )
				{
					pieces.Add( piece );
					frames.Add( subjectFrames[s * 3] );
					frames.Add( subjectFrames[s * 3 + 1] );
					frames.Add( subjectFrames[s * 3 + 2] );
					materials.Add( material );
					maps.Add( subjectMaps[s] );
				}
			}
			removed.Add( index );
		}
		_statCut += removed.Count;
		_statPieces += pieces.Count;

		if ( removed.Count == 0 ) return false;

		RememberOriginal( mc );
		foreach ( var index in removed ) ForgetFace( mc, index );
		// Straight from their numbers: going through every face of the mesh to find them, in script, was most
		// of the cost of a hole in a wall that already has a lot of them
		// (That takes their corners with them too.)
		mesh.RemoveFaces( removed.Select( i => mesh.FaceHandleFromIndex( i ) ).ToArray() );

		var added = new List<int>();
		AddPieces( mesh, tx, pieces, frames, materials, maps, added );
		AddToIndex( mc, added );
		return true;
	}

	/// <summary>
	/// Where a polygon is: -1 wholly outside one of the volume's planes, 1 wholly inside all of them, 0 across
	/// the surface. Most faces near a hole are outside or inside, which settles them cheaply - clipping a face
	/// is slow in script. <paramref name="crossing"/> gets the planes that aren't wholly past the polygon, the
	/// only ones that can cut it. A sphere around the polygon settles most planes in one go: a blast has a
	/// hundred, and testing every corner against each was most of its cost.
	/// </summary>
	static int Classify( Vector4[] planes, Vector3[] normals, List<Vector3> corners, List<Vector4> crossing )
	{
		crossing.Clear();
		var middle = Vector3.Zero;
		foreach ( var c in corners ) middle += c;
		middle /= corners.Count;
		var size = 0f;
		foreach ( var c in corners ) size = MathF.Max( size, c.Distance( middle ) );
		size += 0.02f;

		for ( int i = 0; i < planes.Length; i++ )
		{
			var normal = normals[i];
			var w = planes[i].w;
			var m = Vector3.Dot( normal, middle ) - w;
			if ( m < -size ) continue;
			if ( m > size ) return -1;

			var outside = true;
			var inside = true;
			foreach ( var c in corners )
			{
				var d = Vector3.Dot( normal, c ) - w;
				if ( d <= 0.01f ) outside = false;
				if ( d > -0.01f ) inside = false;
			}
			if ( outside ) return -1;
			if ( !inside ) crossing.Add( planes[i] );
		}
		return crossing.Count == 0 ? 1 : 0;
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
		var v = Vector3.Cross( normal, u );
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
		var v = Vector3.Cross( normal, u );
		var origin = normal * Vector3.Dot( normal, points[0] );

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
	/// Where a convex volume meets a plane: a convex polygon in the plane's coordinates, or nothing. Only
	/// worked out within the box given, which is all that's needed.
	/// </summary>
	static Vector2[] CrossSection( List<Vector4> planes, Vector3 origin, Vector3 u, Vector3 v, Vector2 min, Vector2 max )
	{
		var poly = DestructionPolygon.Box( min, max );
		foreach ( var p in planes )
		{
			var normal = new Vector3( p.x, p.y, p.z );
			poly = DestructionPolygon.ClipLinear( poly, Vector3.Dot( normal, u ), Vector3.Dot( normal, v ), p.w - Vector3.Dot( normal, origin ) );
			if ( poly.Length < 3 ) break;
		}
		return poly;
	}

	/// <summary>
	/// One convex piece of a face minus the hole. Pieces bigger than a grid cell are first cut down: the part
	/// inside the block of cells around the hole is split cell by cell, the rest is kept whole. That keeps the
	/// pieces near holes small, so later holes nearby only ever touch a few of them.
	/// </summary>
	static void CutSubject( Vector2[] subject, Vector2[] hole, float cell, List<Vector2[]> output )
	{
		if ( !DestructionPolygon.Overlaps( subject, hole ) )
		{
			output.Add( subject );
			return;
		}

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
		var from = float.MaxValue;
		var to = float.MinValue;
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
	static void AddPieces( PolygonMesh mesh, Transform tx, List<Vector2[]> pieces, List<Vector3> frames, List<Material> materials, List<Vector3[]> maps, List<int> added )
	{
		// A corner on a side would only make a triangle with no area, or be left unused
		for ( int i = 0; i < pieces.Count; i++ ) pieces[i] = DestructionPolygon.WithoutStraightCorners( pieces[i] );

		var local = new List<Vector3>();
		for ( int i = 0; i < pieces.Count; i++ )
		{
			if ( pieces[i].Length < 3 ) continue;
			foreach ( var p in pieces[i] ) local.Add( tx.PointToLocal( To3D( p, frames[i * 3], frames[i * 3 + 1], frames[i * 3 + 2] ) ) );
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

	/// <summary>
	/// The inside of a bullet hole, added to the mesh that was hit: a tube through a skin, or a shallow pit.
	/// A tube only goes along the edges of the rim with surface next to them - elsewhere it would stand in an
	/// older hole. A pit always gets all of its lining: where it overlaps another pit their linings cross,
	/// which reads as a ridge, rather than leaving a gap.
	/// </summary>
	void AddHoleLining( MeshComponent mc, Vector2[] hole, bool[] lined, Vector2 centre, Vector3 origin, Vector3 u, Vector3 v, Vector3 n, bool through, float depth, Material material )
	{
		RememberOriginal( mc );
		var mesh = mc.Mesh;
		var tx = mc.WorldTransform;
		var axis = To3D( centre, origin, u, v );
		var polys = new List<Vector3[]>();

		for ( int i = 0; i < hole.Length; i++ )
		{
			if ( through && !lined[i] ) continue;

			var a = To3D( hole[i], origin, u, v );
			var b = To3D( hole[(i + 1) % hole.Length], origin, u, v );

			if ( through )
			{
				polys.Add( Facing( new Vector3[] { a, b, b - n * depth, a - n * depth }, axis - (a + b) * 0.5f ) );
				continue;
			}

			// A pit: rim, a ring part way down and in, and the bottom
			var ai = axis + (a - axis) * 0.55f - n * depth * 0.75f;
			var bi = axis + (b - axis) * 0.55f - n * depth * 0.75f;
			var bottom = axis - n * depth;
			polys.Add( Facing( new Vector3[] { a, b, bi, ai }, n ) );
			polys.Add( Facing( new Vector3[] { ai, bi, bottom }, n ) );
		}

		var added = new List<int>();
		AddLiningFaces( mesh, tx, polys, material, added );
		AddToIndex( mc, added );
	}

	/// <summary>
	/// The corners, in the order that makes the face look roughly towards <paramref name="facing"/>.
	/// </summary>
	static Vector3[] Facing( Vector3[] corners, Vector3 facing )
	{
		var normal = Vector3.Cross( corners[1] - corners[0], corners[2] - corners[0] );
		if ( Vector3.Dot( normal, facing ) < 0f ) Array.Reverse( corners );
		return corners;
	}

	/// <summary>
	/// Add a bullet hole's lining faces (triangles and quads), darkened, with all their corners in one go.
	/// </summary>
	static void AddLiningFaces( PolygonMesh mesh, Transform tx, List<Vector3[]> polys, Material material, List<int> added )
	{
		var local = new List<Vector3>();
		foreach ( var poly in polys )
			foreach ( var p in poly ) local.Add( tx.PointToLocal( p ) );
		var h = mesh.AddVertices( local.ToArray() );

		var first = 0;
		foreach ( var poly in polys )
		{
			var face = poly.Length == 4 ? mesh.AddFace( h[first], h[first + 1], h[first + 2], h[first + 3] ) : mesh.AddFace( h[first], h[first + 1], h[first + 2] );
			first += poly.Length;
			added.Add( int.Parse( face.ToString() ) );
			if ( material is not null ) mesh.SetFaceMaterial( face, material );
			mesh.TextureAlignToGrid( tx, face );
			foreach ( var he in mesh.GetFaceEdges( face ) ) mesh.SetVertexColor( he, Shades[0] );
		}
	}

	/// <summary>
	/// The inside of a blast crater, added to a map mesh: the faces DestructionCrater planned, already facing
	/// into the hole. Returns how many faces it added.
	/// </summary>
	int AddCraterLining( MeshComponent mc, DestructionCrater crater, Transform cutterWorld, Material material )
	{
		RememberOriginal( mc );
		var mesh = mc.Mesh;
		var tx = mc.WorldTransform;
		var added = new List<int>();

		// Faces share corners, so the crater is one piece
		var local = new Vector3[crater.Points.Count];
		for ( int i = 0; i < local.Length; i++ ) local[i] = tx.PointToLocal( cutterWorld.PointToWorld( crater.Points[i] ) );
		var h = mesh.AddVertices( local );

		foreach ( var p in crater.Faces )
		{
			// Quads stay quads, anything else (they're convex) becomes a fan of triangles
			var quad = p.Length == 4;
			var count = quad ? 1 : p.Length - 2;
			for ( int k = 0; k < count; k++ )
			{
				var face = quad ? mesh.AddFace( h[p[0]], h[p[1]], h[p[2]], h[p[3]] ) : mesh.AddFace( h[p[0]], h[p[k + 1]], h[p[k + 2]] );
				added.Add( int.Parse( face.ToString() ) );
				if ( material is not null ) mesh.SetFaceMaterial( face, material );
				mesh.TextureAlignToGrid( tx, face );
				foreach ( var he in mesh.GetFaceEdges( face ) ) mesh.SetVertexColor( he, Shades[1] );
			}
		}

		// Drop the corners no face used
		mesh.RemoveBadGeometry();
		AddToIndex( mc, added );
		return added.Count;
	}

	// Vehicles. A car hitting the map hard enough knocks a crater into it; the harder, the bigger. Scripts
	// can't listen to collisions or the cars' impact event, so the host watches each car's speed instead:
	// a big sudden drop is a crash, and a trace along the way it was going finds what it hit.

	public const float CrashSpeed = 450f;
	public const float BigCrashSpeed = 1400f;
	readonly Dictionary<GameObject, Vector3> _carVelocity = new();
	readonly Dictionary<GameObject, float> _nextCrash = new();

	void WatchCars()
	{
		foreach ( var car in Scene.GetAllComponents<FourWheelVehicle>() )
		{
			var body = car.GetComponent<Rigidbody>();
			if ( !body.IsValid() ) continue;

			var key = car.GameObject;
			var velocity = body.Velocity;
			var before = _carVelocity.ContainsKey( key ) ? _carVelocity[key] : velocity;
			_carVelocity[key] = velocity;

			// How much of the speed it had along its old heading was lost since last frame
			var speed = before.Length;
			if ( speed < CrashSpeed ) continue;
			var heading = before / speed;
			var lost = speed - Vector3.Dot( velocity, heading );
			if ( lost < CrashSpeed ) continue;

			OnCarImpact( car, heading, lost );
		}

		if ( _carVelocity.Count > 64 ) _carVelocity.Clear();
	}

	void OnCarImpact( FourWheelVehicle car, Vector3 heading, float speed )
	{
		var key = car.GameObject;
		if ( _nextCrash.ContainsKey( key ) && Time.Now < _nextCrash[key] ) return;

		// What it ran into: trace from the middle of the car the way it was going, a bit past its front
		var bounds = key.GetBounds();
		var from = bounds.Center;
		var reach = bounds.Size.Length * 0.5f + 32f;
		var tr = Scene.Trace.Ray( from, from + heading * reach ).WithTag( "world" ).WithoutTags( DestructionCompiledMap.NotSolid ).Run();
		if ( !tr.Hit ) return;

		_nextCrash[key] = Time.Now + 0.4f;

		var size = MathX.Remap( speed, CrashSpeed, BigCrashSpeed, 14f, 56f );
		RequestBlast( tr.HitPosition - tr.Normal * size * 0.35f, size );
	}

	/// <summary>
	/// Host: keep a map mesh as the map had it before its first cut, so a cleanup can put it back.
	/// </summary>
	void RememberOriginal( MeshComponent mc )
	{
		if ( Networking.IsHost && !_originals.ContainsKey( mc ) ) _originals[mc] = Json.Serialize( mc.Mesh );
	}

	// Counted by LINQ rather than a loop here: script loops are slow, LINQ runs natively.
	static int CountFaces( PolygonMesh mesh ) => mesh.FaceHandles.Count();
	static int CountVertices( PolygonMesh mesh ) => mesh.VertexHandles.Count();

	//
	// Face index. Looking at every face of a mesh to find the ones near a hole gets slower with every hole in
	// it, so each map mesh gets an index the first time it's cut: each face's bounding sphere, filed by the
	// grid cell its centre is in, or in a list of its own when it's big. A face keeps its number in the mesh
	// when others are removed or added, so the index is kept up to date as faces are cut and added rather
	// than built again. Each machine keeps its own; it only decides which faces to look at.
	//
	// (Scripts can't put their own types in collections, so it's parallel lists, one slot per mesh.)
	//

	const float IndexCell = 64f;
	readonly Dictionary<MeshComponent, int> _indexSlots = new();
	readonly List<PolygonMesh> _indexMeshes = new();
	readonly List<List<float>> _indexBounds = new();
	readonly List<Dictionary<long, List<int>>> _indexCells = new();
	readonly List<List<int>> _indexLarge = new();

	/// <summary>
	/// The mesh's slot in the index, filing all its faces if it's new or its mesh was replaced (a cleanup).
	/// </summary>
	int IndexSlot( MeshComponent mc )
	{
		int slot;
		if ( _indexSlots.ContainsKey( mc ) )
		{
			slot = _indexSlots[mc];
			if ( _indexMeshes[slot] == mc.Mesh ) return slot;
		}
		else
		{
			slot = _indexMeshes.Count;
			_indexSlots[mc] = slot;
			_indexMeshes.Add( null );
			_indexBounds.Add( new List<float>() );
			_indexCells.Add( new Dictionary<long, List<int>>() );
			_indexLarge.Add( new List<int>() );
		}

		_indexMeshes[slot] = mc.Mesh;
		_indexBounds[slot].Clear();
		_indexCells[slot].Clear();
		_indexLarge[slot].Clear();

		var all = new List<int>();
		// (A face's ToString is its number. Scripts can't read its Index.)
		foreach ( var face in mc.Mesh.FaceHandles ) all.Add( int.Parse( face.ToString() ) );
		IndexFaces( mc, slot, all );
		return slot;
	}

	/// <summary>
	/// File faces just added to a mesh.
	/// </summary>
	void AddToIndex( MeshComponent mc, List<int> faces )
	{
		if ( _indexSlots.ContainsKey( mc ) && _indexMeshes[_indexSlots[mc]] == mc.Mesh ) IndexFaces( mc, _indexSlots[mc], faces );
		else IndexSlot( mc );
	}

	/// <summary>
	/// Take out a face that's being removed. (Left in its cell, but marked gone.)
	/// </summary>
	void ForgetFace( MeshComponent mc, int index )
	{
		if ( !_indexSlots.ContainsKey( mc ) ) return;
		var bounds = _indexBounds[_indexSlots[mc]];
		if ( index * 4 + 3 < bounds.Count ) bounds[index * 4 + 3] = -1f;
	}

	void IndexFaces( MeshComponent mc, int slot, List<int> faces )
	{
		var mesh = mc.Mesh;
		var tx = mc.WorldTransform;
		var bounds = _indexBounds[slot];
		var cells = _indexCells[slot];
		var corners = new List<Vector3>();

		foreach ( var index in faces )
		{
			var face = mesh.FaceHandleFromIndex( index );
			if ( mesh.GetFaceEdges( face ).Length < 3 ) continue;
			var verts = mesh.GetFaceVertices( face );

			corners.Clear();
			var centre = Vector3.Zero;
			foreach ( var vert in verts )
			{
				var w = tx.PointToWorld( mesh.GetVertexPosition( vert ) );
				corners.Add( w );
				centre += w;
			}
			centre /= corners.Count;
			var radius = 0f;
			foreach ( var c in corners ) radius = MathF.Max( radius, c.Distance( centre ) );

			while ( bounds.Count < index * 4 + 4 ) bounds.Add( -1f );
			bounds[index * 4] = centre.x;
			bounds[index * 4 + 1] = centre.y;
			bounds[index * 4 + 2] = centre.z;
			bounds[index * 4 + 3] = radius;

			if ( radius > IndexCell * 0.5f )
			{
				_indexLarge[slot].Add( index );
				continue;
			}

			var key = CellKey( (int)MathF.Floor( centre.x / IndexCell ), (int)MathF.Floor( centre.y / IndexCell ), (int)MathF.Floor( centre.z / IndexCell ) );
			if ( !cells.ContainsKey( key ) ) cells[key] = new List<int>();
			cells[key].Add( index );
		}
	}

	static long CellKey( int x, int y, int z ) => ((long)(x + 32768) << 32) | ((long)(y + 32768) << 16) | (long)(z + 32768);

	/// <summary>
	/// The faces of a mesh that may reach into a sphere, in order.
	/// </summary>
	void FacesNear( MeshComponent mc, Vector3 centre, float radius, List<int> output )
	{
		var slot = IndexSlot( mc );
		var bounds = _indexBounds[slot];
		var cells = _indexCells[slot];

		// Small faces are within half a cell of their centre
		var reach = radius + IndexCell * 0.5f;
		var x0 = (int)MathF.Floor( (centre.x - reach) / IndexCell );
		var y0 = (int)MathF.Floor( (centre.y - reach) / IndexCell );
		var z0 = (int)MathF.Floor( (centre.z - reach) / IndexCell );
		var x1 = (int)MathF.Floor( (centre.x + reach) / IndexCell );
		var y1 = (int)MathF.Floor( (centre.y + reach) / IndexCell );
		var z1 = (int)MathF.Floor( (centre.z + reach) / IndexCell );

		for ( int x = x0; x <= x1; x++ )
			for ( int y = y0; y <= y1; y++ )
				for ( int z = z0; z <= z1; z++ )
				{
					var key = CellKey( x, y, z );
					if ( !cells.ContainsKey( key ) ) continue;
					foreach ( var index in cells[key] )
						if ( Reaches( bounds, index, centre, radius ) ) output.Add( index );
				}

		foreach ( var index in _indexLarge[slot] )
			if ( Reaches( bounds, index, centre, radius ) ) output.Add( index );

		output.Sort();
		for ( int i = output.Count - 1; i > 0; i-- )
			if ( output[i] == output[i - 1] ) output.RemoveAt( i );
	}

	static bool Reaches( List<float> bounds, int index, Vector3 centre, float radius )
	{
		var r = bounds[index * 4 + 3];
		if ( r < 0f ) return false;
		var d = new Vector3( bounds[index * 4], bounds[index * 4 + 1], bounds[index * 4 + 2] ).Distance( centre );
		return d <= radius + r + 0.5f;
	}

	/// <summary>
	/// The material of the face of this mesh closest to a point, looking this far around it.
	/// </summary>
	Material MaterialAt( MeshComponent mc, Vector3 point, float range )
	{
		if ( !IsMapMesh( mc ) ) return null;

		var near = new List<int>();
		FacesNear( mc, point, range, near );

		var mesh = mc.Mesh;
		var tx = mc.WorldTransform;
		var corners = new List<Vector3>();
		Material best = null;
		var bestDistance = float.MaxValue;
		foreach ( var index in near )
		{
			var face = mesh.FaceHandleFromIndex( index );
			if ( mesh.GetFaceEdges( face ).Length < 3 || mesh.IsFaceHidden( face ) ) continue;
			var verts = mesh.GetFaceVertices( face );
			var material = mesh.GetFaceMaterial( face );
			if ( material is null ) continue;

			corners.Clear();
			foreach ( var vert in verts ) corners.Add( tx.PointToWorld( mesh.GetVertexPosition( vert ) ) );
			for ( int i = 1; i + 1 < corners.Count; i++ )
			{
				var d = DestructionInsideTest.DistanceToTriangle( point, corners[0], corners[i], corners[i + 1] );
				if ( d >= bestDistance ) continue;
				bestDistance = d;
				best = material;
			}
		}
		return best;
	}

	//
	// Debris: a few chunks of what was hit thrown out of the hole, and dust. Every machine makes its own - it's
	// only for show, so it doesn't have to match, and isn't networked. Nor is it in physics: players and props
	// would trip over it. Each chunk just flies on its own arc, falling and bouncing off the map until it
	// settles.
	//

	const int MaxDebris = 64;
	const float DebrisLife = 6f;
	const float DebrisGravity = 800f;
	readonly List<GameObject> _debris = new();
	readonly List<float> _debrisDeath = new();
	readonly List<Vector3> _debrisVelocity = new();
	readonly List<Vector3> _debrisSpin = new();
	readonly List<float> _debrisSize = new();
	Model _chunkModel;

	void SpawnDebris( Vector3 position, Vector3 away, Material material, int count, float size, float speed )
	{
		if ( _warming || count <= 0 ) return;

		if ( _chunkModel is null ) _chunkModel = Model.Load( "models/dev/box.vmdl" );
		if ( _chunkModel is null || _chunkModel.IsError ) return;
		var unit = MathF.Max( _chunkModel.Bounds.Size.x, 1f );

		for ( int i = 0; i < count; i++ )
		{
			var direction = (away + Vector3.Random * 0.8f).Normal;
			var s = size * Game.Random.Float( 0.5f, 1.2f );

			var go = new GameObject( false, "debris" );
			go.Flags |= GameObjectFlags.NotSaved;
			go.NetworkMode = NetworkMode.Never;
			go.Tags.Add( "debris" );
			go.WorldPosition = position + direction * s;
			go.WorldRotation = Rotation.Random;
			go.WorldScale = new Vector3( 1f, Game.Random.Float( 0.5f, 1f ), Game.Random.Float( 0.35f, 0.8f ) ) * (s / unit);

			var renderer = go.AddComponent<ModelRenderer>();
			renderer.Model = _chunkModel;
			if ( material is not null ) renderer.MaterialOverride = material;
			renderer.Tint = new Color( 0.7f, 0.68f, 0.65f );
			go.Enabled = true;

			_debris.Add( go );
			_debrisDeath.Add( Time.Now + DebrisLife * Game.Random.Float( 0.8f, 1.2f ) );
			_debrisVelocity.Add( direction * speed * Game.Random.Float( 0.5f, 1f ) );
			_debrisSpin.Add( Vector3.Random * 600f );
			_debrisSize.Add( s );
		}

		while ( _debris.Count > MaxDebris ) RemoveDebris( 0 );
	}

	void RemoveDebris( int i )
	{
		if ( _debris[i].IsValid() ) _debris[i].Destroy();
		_debris.RemoveAt( i );
		_debrisDeath.RemoveAt( i );
		_debrisVelocity.RemoveAt( i );
		_debrisSpin.RemoveAt( i );
		_debrisSize.RemoveAt( i );
	}

	/// <summary>
	/// Move the chunks still flying, and take away the ones whose time is up.
	/// </summary>
	void UpdateDebris()
	{
		var dt = Time.Delta;
		for ( int i = _debris.Count - 1; i >= 0; i-- )
		{
			var go = _debris[i];
			if ( !go.IsValid() || _debrisDeath[i] < Time.Now )
			{
				RemoveDebris( i );
				continue;
			}

			// Settled
			var velocity = _debrisVelocity[i];
			if ( velocity == Vector3.Zero ) continue;

			velocity += Vector3.Down * DebrisGravity * dt;
			var from = go.WorldPosition;
			var tr = Scene.Trace.Ray( from, from + velocity * dt ).WithAnyTags( "world", DestructionInsideTest.GroundTag ).WithoutTags( DestructionCompiledMap.NotSolid ).Run();
			if ( tr.Hit )
			{
				// Bounce off what it hit, losing most of its speed, until it's too slow to bother
				go.WorldPosition = tr.HitPosition + tr.Normal * _debrisSize[i] * 0.3f;
				velocity = (velocity - tr.Normal * Vector3.Dot( velocity, tr.Normal ) * 2f) * 0.3f;
				if ( velocity.Length < 40f ) velocity = Vector3.Zero;
			}
			else
			{
				go.WorldPosition = tr.EndPosition;
			}

			if ( velocity != Vector3.Zero )
			{
				var spin = _debrisSpin[i] * dt;
				go.WorldRotation = go.WorldRotation * Rotation.From( spin.x, spin.y, spin.z );
			}
			_debrisVelocity[i] = velocity;
		}
	}

	/// <summary>
	/// A few puffs of the impact dust weapons make on concrete, around a blast.
	/// </summary>
	void SpawnDust( Vector3 position, Vector3 away, float radius )
	{
		if ( _warming ) return;

		var puffs = radius > 32f ? 4 : 2;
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
	/// runtime, so switch it off and on.
	/// </summary>
	static void Refresh( MeshComponent mc )
	{
		mc.Enabled = false;
		mc.Enabled = true;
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

/// <summary>
/// The shape a blast removes: a lumpy, randomly turned ball, made of flat faces. Convex, so it can be cut out
/// as a volume.
/// </summary>
public sealed class DestructionBlastShape
{
	public Vector3[] Points;
	public List<int[]> Faces;
	Vector3[] _normals;
	Vector3 _scale;

	public float OuterRadius => MathF.Max( _scale.x, MathF.Max( _scale.y, _scale.z ) );

	/// <summary>
	/// The planes of its faces in the world, facing out: (normal, distance).
	/// </summary>
	public Vector4[] WorldPlanes( Transform cutterWorld )
	{
		var planes = new Vector4[_normals.Length];
		for ( int i = 0; i < planes.Length; i++ )
		{
			var n = (cutterWorld.Rotation * _normals[i]).Normal;
			planes[i] = new Vector4( n, Vector3.Dot( n, cutterWorld.PointToWorld( Points[Faces[i][0]] ) ) );
		}
		return planes;
	}

	public static DestructionBlastShape Create( float radius, Random rng )
	{
		// Squash it a bit, so blasts don't all look the same
		var scale = new Vector3( 0.85f + rng.NextSingle() * 0.3f, 0.85f + rng.NextSingle() * 0.3f, 0.85f + rng.NextSingle() * 0.3f ) * radius;
		return CreateEllipsoid( scale, radius > 64f ? 16 : 12, radius > 64f ? 10 : 8 );
	}

	/// <summary>
	/// A ball stretched to these half-sizes, with its poles on z. With an even number of rings one ring lies
	/// exactly on z = 0.
	/// </summary>
	public static DestructionBlastShape CreateEllipsoid( Vector3 scale, int segments, int rings )
	{
		var points = new List<Vector3> { new Vector3( 0, 0, 1 ) * scale };
		for ( int i = 1; i < rings; i++ )
		{
			var theta = MathF.PI * i / rings;
			for ( int j = 0; j < segments; j++ )
			{
				var phi = MathF.Tau * j / segments;
				// Snap the middle ring to exactly z = 0
				var z = i * 2 == rings ? 0f : MathF.Cos( theta );
				points.Add( new Vector3( MathF.Sin( theta ) * MathF.Cos( phi ), MathF.Sin( theta ) * MathF.Sin( phi ), z ) * scale );
			}
		}
		points.Add( new Vector3( 0, 0, -1 ) * scale );

		var faces = new List<int[]>();
		for ( int j = 0; j < segments; j++ ) faces.Add( new int[] { 0, Ring( segments, 1, j + 1 ), Ring( segments, 1, j ) } );
		for ( int i = 1; i < rings - 1; i++ )
			for ( int j = 0; j < segments; j++ )
				faces.Add( new int[] { Ring( segments, i, j ), Ring( segments, i, j + 1 ), Ring( segments, i + 1, j + 1 ), Ring( segments, i + 1, j ) } );
		var last = points.Count - 1;
		for ( int j = 0; j < segments; j++ ) faces.Add( new int[] { last, Ring( segments, rings - 1, j ), Ring( segments, rings - 1, j + 1 ) } );

		// Face fronts point along cross(b - a, c - a). Make them all point outwards.
		var normals = new Vector3[faces.Count];
		for ( int k = 0; k < faces.Count; k++ )
		{
			var f = faces[k];
			var n = Vector3.Cross( points[f[1]] - points[f[0]], points[f[2]] - points[f[0]] );
			var center = Vector3.Zero;
			foreach ( var i in f ) center += points[i];
			center /= f.Length;
			if ( Vector3.Dot( n, center ) < 0 )
			{
				var flipped = new int[f.Length];
				for ( int i = 0; i < f.Length; i++ ) flipped[i] = f[f.Length - 1 - i];
				faces[k] = flipped;
				n = -n;
			}
			normals[k] = n.Normal;
		}

		var pointArray = new Vector3[points.Count];
		for ( int i = 0; i < pointArray.Length; i++ ) pointArray[i] = points[i];

		return new DestructionBlastShape { Points = pointArray, Faces = faces, _normals = normals, _scale = scale };
	}

	static int Ring( int segments, int i, int j ) => 1 + (i - 1) * segments + (j % segments);
}

/// <summary>
/// The lining of a hole: the part of the blast shape's surface that's inside the world's solid volume, facing
/// inwards. Faces with corners both in and out are cut where they meet the world's surface, so the lining
/// ends at the rim of the hole instead of sticking out past it.
/// </summary>
public sealed class DestructionCrater
{
	/// <summary>
	/// In the blast shape's space: its corners, then the points where its edges meet the surface.
	/// </summary>
	public List<Vector3> Points = new();
	public List<int[]> Faces = new();

	readonly Dictionary<int, int> _crossings = new();
	readonly Dictionary<MeshComponent, int> _surfaceHits = new();
	readonly Dictionary<MeshComponent, Vector3> _surfacePoints = new();

	/// <summary>
	/// The map mesh most of the rim cut through - the floor you blasted, not the wall beside it - or null.
	/// </summary>
	public MeshComponent SurfaceMesh()
	{
		MeshComponent best = null;
		var most = 0;
		foreach ( var entry in _surfaceHits )
		{
			if ( entry.Value <= most || !entry.Key.IsValid() ) continue;
			most = entry.Value;
			best = entry.Key;
		}
		return best;
	}

	/// <summary>
	/// The middle of where the rim cut through <see cref="SurfaceMesh"/>.
	/// </summary>
	public Vector3 SurfacePoint()
	{
		var best = SurfaceMesh();
		return best is null ? Vector3.Zero : _surfacePoints[best] / _surfaceHits[best];
	}

	public static DestructionCrater Plan( DestructionBlastShape shape, Transform cutterWorld, bool[] inside, DestructionInsideTest test )
	{
		var crater = new DestructionCrater();
		foreach ( var p in shape.Points ) crater.Points.Add( p );

		foreach ( var face in shape.Faces )
		{
			var inCount = 0;
			foreach ( var i in face ) if ( inside[i] ) inCount++;
			if ( inCount == 0 ) continue;

			var clipped = new List<int>();
			for ( int k = 0; k < face.Length; k++ )
			{
				var a = face[k];
				var b = face[(k + 1) % face.Length];
				if ( inside[a] ) clipped.Add( a );
				if ( inside[a] != inside[b] ) clipped.Add( crater.Crossing( a, b, inside[a], shape, cutterWorld, test ) );
			}
			if ( clipped.Count < 3 ) continue;

			// Reversed, so it faces into the hole
			var poly = new int[clipped.Count];
			for ( int k = 0; k < poly.Length; k++ ) poly[k] = clipped[clipped.Count - 1 - k];
			crater.Faces.Add( poly );
		}

		return crater;
	}

	/// <summary>
	/// The point where the edge from corner a to corner b meets the surface. Shared by the two faces on
	/// either side of the edge, so they stay joined.
	/// </summary>
	int Crossing( int a, int b, bool aInside, DestructionBlastShape shape, Transform cutterWorld, DestructionInsideTest test )
	{
		var key = Math.Min( a, b ) * 65536 + Math.Max( a, b );
		if ( _crossings.ContainsKey( key ) ) return _crossings[key];

		var outside = cutterWorld.PointToWorld( shape.Points[aInside ? b : a] );
		var inside = cutterWorld.PointToWorld( shape.Points[aInside ? a : b] );
		var tr = test.SurfaceBetween( outside, inside );
		Points.Add( cutterWorld.PointToLocal( tr.Hit ? tr.HitPosition : (outside + inside) * 0.5f ) );

		var mc = tr.Hit ? tr.GameObject?.GetComponent<MeshComponent>() : null;
		if ( mc.IsValid() && mc.Mesh is not null )
		{
			_surfaceHits[mc] = (_surfaceHits.ContainsKey( mc ) ? _surfaceHits[mc] : 0) + 1;
			_surfacePoints[mc] = (_surfacePoints.ContainsKey( mc ) ? _surfacePoints[mc] : Vector3.Zero) + tr.HitPosition;
		}

		var index = Points.Count - 1;
		_crossings[key] = index;
		return index;
	}
}

/// <summary>
/// Is a point inside the world's solid volume? Physics traces only hit the front of faces, which is what
/// makes this work: from each direction we trace in from outside towards the point, and out from the point.
/// If the trace coming in meets a surface before the trace going out does, the point is behind that surface.
/// Enough directions agreeing means inside.
/// </summary>
public sealed class DestructionInsideTest
{
	public Scene Scene;
	public float RayLength = 256f;

	/// <summary>
	/// The map, if it knows what's solid.
	/// </summary>
	public DestructionCompiledMap Compiled;

	static readonly Vector3[] Directions =
	{
		Vector3.Up, Vector3.Down, Vector3.Forward, Vector3.Backward, Vector3.Left, Vector3.Right,
		new Vector3( 0.577f, 0.577f, 0.577f ), new Vector3( -0.577f, 0.577f, 0.577f ), new Vector3( 0.577f, -0.577f, 0.577f ), new Vector3( -0.577f, -0.577f, 0.577f ),
		new Vector3( 0.577f, 0.577f, -0.577f ), new Vector3( -0.577f, 0.577f, -0.577f ), new Vector3( 0.577f, -0.577f, -0.577f ), new Vector3( -0.577f, -0.577f, -0.577f ),
	};

	public bool IsInside( Vector3 point )
	{
		if ( IsUnderground( point ) ) return true;

		// With solid blocks there's no guessing which side of a wall is a room. The votes are still needed, to
		// tell what's been dug out since.
		var solid = Compiled is not null && Compiled.HasBlocks;
		if ( solid && !Compiled.IsInBlock( point ) ) return false;

		var votes = 0;
		var surfaces = new float[Directions.Length];
		for ( int i = 0; i < Directions.Length; i++ )
		{
			surfaces[i] = -1f;
			var far = point + Directions[i] * RayLength;

			var coming = Trace( far, point );
			if ( !coming.Hit ) continue;
			var surface = RayLength - coming.Distance; // how far the surface it met is from the point

			var going = Trace( point, far );
			if ( !going.Hit || going.Distance > surface - 0.5f )
			{
				votes++;
				surfaces[i] = surface;
			}
		}

		// Plenty of directions find nothing either way (they run along a wall, or into a big solid block),
		// so a minority is enough. Measured on flatgrass: 84% of points just behind a face pass, 5% of points
		// just in front of one do.
		if ( votes < InsideVotes ) return false;
		if ( solid ) return true;

		// A building's outer walls have no inside faces, so a room looks exactly like a solid block to the
		// votes above. What gives it away is size: walls and blocks are thin through the point in some
		// direction, rooms aren't.
		for ( int i = 0; i < Directions.Length; i++ )
		{
			var j = Opposite[i];
			if ( surfaces[i] >= 0f && surfaces[j] >= 0f && surfaces[i] + surfaces[j] <= MaxSolidThickness ) return true;
		}
		return false;
	}

	const int InsideVotes = 4;

	/// <summary>
	/// The thickest anything can be and still count as solid; anything wider all round is a room. Flatgrass's
	/// walls are 8 to 32 units, its rooms a few hundred.
	/// </summary>
	public const float MaxSolidThickness = 96f;

	/// <summary>
	/// The index of the direction pointing the other way, for each of <see cref="Directions"/>.
	/// </summary>
	static readonly int[] Opposite = { 1, 0, 3, 2, 5, 4, 13, 12, 11, 10, 9, 8, 7, 6 };

	/// <summary>
	/// Maps like flatgrass are a shell: the ground is a surface with nothing under it, not even terrain. Treat
	/// anything with a floor above it and nothing at all below it as solid earth, so blasts into the ground
	/// make craters instead of opening onto the void.
	/// </summary>
	public bool IsUnderground( Vector3 point )
	{
		var above = Trace( point + Vector3.Up * RayLength, point );
		// (However steep: it can be the side of an older crater.)
		if ( !above.Hit || above.Normal.z < 0.01f ) return false;

		// Anything below - another floor, the terrain - means this is just air under something
		return !Trace( point, point + Vector3.Down * 8192f ).Hit;
	}

	/// <summary>
	/// Where the world's surface is between a point outside it and a point inside it.
	/// </summary>
	public SceneTraceResult SurfaceBetween( Vector3 outside, Vector3 inside ) => Trace( outside, inside );

	/// <summary>
	/// Tag we put on terrain, so traces can treat it as ground. It can't be cut, but craters next to it
	/// need to know it's solid.
	/// </summary>
	public const string GroundTag = "destruction_ground";

	SceneTraceResult Trace( Vector3 from, Vector3 to )
	{
		return Scene.Trace.Ray( from, to ).WithAnyTags( "world", GroundTag ).WithoutTags( DestructionCompiledMap.NotSolid ).Run();
	}

	/// <summary>
	/// The map surface nearest a point. Traces come in towards the point from around it, since a blast centre
	/// often sits right on a surface.
	/// </summary>
	public SceneTraceResult NearestSurface( Vector3 point, float range )
	{
		var bestDistance = float.MaxValue;
		SceneTraceResult best = default;
		foreach ( var dir in Directions )
		{
			var tr = Trace( point + dir * range, point );
			if ( !tr.Hit ) continue;

			var distance = tr.HitPosition.Distance( point );
			if ( distance >= bestDistance || tr.GameObject?.GetComponent<MeshComponent>() is null ) continue;
			bestDistance = distance;
			best = tr;
		}
		return best;
	}

	public static float DistanceToTriangle( Vector3 p, Vector3 a, Vector3 b, Vector3 c )
	{
		// Distance to the plane when the point lies over the triangle, otherwise to the nearest corner.
		// Good enough for picking a material.
		var n = Vector3.Cross( b - a, c - a );
		if ( n.Length < 1e-6f ) return float.MaxValue;
		n = n.Normal;
		var dist = Vector3.Dot( p - a, n );
		var proj = p - n * dist;
		if ( SameSide( a, b, proj, n ) && SameSide( b, c, proj, n ) && SameSide( c, a, proj, n ) ) return MathF.Abs( dist );
		return MathF.Min( p.Distance( a ), MathF.Min( p.Distance( b ), p.Distance( c ) ) );
	}

	static bool SameSide( Vector3 x, Vector3 y, Vector3 proj, Vector3 n ) => Vector3.Dot( Vector3.Cross( y - x, proj - x ), n ) >= 0f;
}
