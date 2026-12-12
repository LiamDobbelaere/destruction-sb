//
// World destruction for the sandbox gamemode.
//
// Explosions, the Destruction toolgun mode, car crashes and bullets punch holes in the map's editor meshes
// (MeshComponent). Terrain is left alone: it's a heightmap, far too coarse here (39 units a sample) to dig into.
// Map meshes are open shells - faces nobody can see were deleted - so they can't be cut as solids one by one.
// Instead each blast does two things:
//
//  1. Clip: every map mesh the blast touches gets the blast's shape subtracted. The boolean's own "inside" faces
//     are thrown away, because for an open shell the boolean can't know what's inside. What's left is the
//     surface with a hole in it.
//  2. Crater: the inside of the hole is built separately, from the blast shape turned inside out. Only the parts
//     that are inside the world's solid volume are kept. The map as a whole is close to watertight even though
//     its pieces aren't, so "inside" is answered with physics traces against it (see DestructionInsideTest).
//     A blast that goes through a thin wall or floor gets no crater - just a hole.
//
// Networking:
//  - The host decides blasts and sends everyone the same small message (position, radius, seed). Every machine
//    cuts the map's meshes itself, with the same maths, so they all match.
//  - Bullet holes are small enough that every machine also works out their lining, which goes into the map
//    mesh that was hit - so they need no network objects and reach late joiners in the snapshot too.
//  - Blast craters are built by the host only and network spawned. When a later blast cuts into one, the host
//    replaces it with a new one, so nobody else ever edits them.
//  - Players who join later get the cut map meshes in the scene snapshot and the craters as network objects,
//    so they need nothing extra.
//  - A map cleanup: the host sends everyone each map mesh as it was, and removes the craters.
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
	/// Tag on the crater meshes the host creates.
	/// </summary>
	public const string CraterTag = "destruction_crater";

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
	int _applied;

	/// <summary>
	/// Host: each map mesh as it was before its first cut, so a cleanup can put it back.
	/// </summary>
	readonly Dictionary<MeshComponent, string> _originals = new();

	/// <summary>
	/// Host: the craters it has spawned.
	/// </summary>
	readonly List<GameObject> _craters = new();

	/// <summary>
	/// How long the last blast's steps took, for tuning.
	/// </summary>
	public string LastTimings;

	bool _warmedUp;

	public WorldDestruction( Scene scene ) : base( scene )
	{
		_systems.Add( this );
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
	/// Put every cut mesh back the way the map had it and remove the craters. Only the host knows them all -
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
			if ( entry.Key.IsValid() ) RestoreMesh( entry.Key.GameObject.Id, entry.Value );
		}
		_originals.Clear();
		_baseFaces.Clear();
		_holePosition.Clear(); _holeNormal.Clear(); _holeRadius.Clear(); _holeDepth.Clear(); _holeThickness.Clear(); _holeSeed.Clear();

		foreach ( var go in _craters )
			if ( go.IsValid() ) go.Destroy();
		_craters.Clear();
	}

	[Rpc.Broadcast( NetFlags.HostOnly )]
	static void RestoreMesh( Guid gameObjectId, string json )
	{
		var system = GetCurrent();
		if ( system is null ) return;

		// (Scripts can't look objects up by id, so search.)
		foreach ( var mc in system.Scene.GetAllComponents<MeshComponent>() )
		{
			if ( mc.GameObject.Id != gameObjectId ) continue;
			mc.Mesh = Json.Deserialize<PolygonMesh>( json );
			Refresh( mc );
			return;
		}
	}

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
		long craterSum = 0;
		var meshes = 0;
		var craters = 0;
		foreach ( var mc in system.Scene.GetAllComponents<MeshComponent>() )
		{
			if ( !mc.IsValid() || mc.Mesh is null || !mc.Tags.Has( "world" ) ) continue;
			var value = CountFaces( mc.Mesh ) * 31 + CountVertices( mc.Mesh );
			if ( mc.Tags.Has( CraterTag ) ) { craters++; craterSum += value; }
			else { meshes++; map += value; }
		}
		Log.Info( $"WorldDestruction: [{label}] map checksum {map} over {meshes} meshes, craters {craters} checksum {craterSum}, {system._applied} blasts applied here" );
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

		if ( _pendingIds.Count == 0 ) return;

		RealTimeSince started = 0;
		while ( _pendingIds.Count > 0 && started * 1000f < FrameBudgetMs )
		{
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
	/// Scripts are compiled the first time each method runs, which made the first blast hitch for over half a
	/// second. Run everything once on something that isn't in the world, while the map's still loading in.
	/// </summary>
	void WarmUp()
	{
		foreach ( var terrain in Scene.GetAllComponents<Terrain>() )
			terrain.GameObject.Tags.Add( DestructionInsideTest.GroundTag );

		try
		{
			var shape = DestructionBlastShape.Create( 32f, new Random( 1 ) );
			var target = DestructionBlastShape.Create( 64f, new Random( 2 ) ).Mesh;
			CutMesh( target, shape, new Transform( new Vector3( 0, 0, 64 ) ) );

			var faraway = new Transform( new Vector3( 0, 0, -100000f ) );
			var test = new DestructionInsideTest { Scene = Scene, RayLength = 96f };
			test.IsInside( faraway.Position );
			test.NearestMaterial( faraway.Position, 32f );

			var inside = new bool[shape.Points.Length];
			for ( int i = 0; i < inside.Length; i++ ) inside[i] = shape.Points[i].z < 0f;
			BuildCraterMesh( DestructionCrater.Plan( shape, faraway, inside, test ), faraway, null );
		}
		catch ( Exception e )
		{
			Log.Warning( $"WorldDestruction: warm-up failed: {e.Message}" );
		}
	}

	void Apply( int id, Vector3 position, float radius, int seed )
	{
		RealTimeSince timer = 0;
		var isHost = Networking.IsHost;

		var rng = new Random( seed );
		var shape = DestructionBlastShape.Create( radius, rng );
		var rotation = Rotation.From( rng.NextSingle() * 360f, rng.NextSingle() * 360f, rng.NextSingle() * 360f );
		var cutterWorld = new Transform( position, rotation );

		// Meshes whose collision the blast overlaps. The shape is squashed by up to 15%, so ask a bit wider.
		// Everyone cuts the map's meshes; only the host cuts craters.
		var mapMeshes = new List<MeshComponent>();
		var craterMeshes = new List<MeshComponent>();
		foreach ( var go in Scene.FindInPhysics( new Sphere( position, radius * 1.2f ) ) )
		{
			var mc = go.GetComponent<MeshComponent>();
			if ( !mc.IsValid() || !mc.Enabled || mc.Mesh is null || !mc.Tags.Has( "world" ) ) continue;

			if ( !mc.Tags.Has( CraterTag ) ) { if ( !mapMeshes.Contains( mc ) ) mapMeshes.Add( mc ); }
			else if ( isHost && !craterMeshes.Contains( mc ) ) craterMeshes.Add( mc );
		}

		if ( mapMeshes.Count + craterMeshes.Count == 0 )
		{
			Log.Info( $"WorldDestruction: blast {id} at {position} touched nothing" );
			return;
		}
		var gatherMs = timer * 1000f;

		// 1. Host: plan the crater. Which corners of the blast shape are inside the world, and where its
		// edges meet the surface, is asked before cutting - the hole would let the traces through.
		DestructionCrater crater = null;
		Material material = null;
		if ( isHost )
		{
			var test = new DestructionInsideTest { Scene = Scene, RayLength = MathF.Max( radius * 3f, 96f ) };
			var inside = new bool[shape.Points.Length];
			var anyInside = false;
			for ( int i = 0; i < inside.Length; i++ )
			{
				inside[i] = test.IsInside( cutterWorld.PointToWorld( shape.Points[i] ) );
				anyInside |= inside[i];
			}

			if ( anyInside )
			{
				crater = DestructionCrater.Plan( shape, cutterWorld, inside, test );
				material = crater.SurfaceMaterial() ?? test.NearestMaterial( position, radius * 1.5f );
				if ( material is null && mapMeshes.Count > 0 ) material = DestructionInsideTest.MaterialNear( mapMeshes[0], position );
			}
		}
		var planMs = timer * 1000f;

		// 2. Cut the hole.
		var cutCount = 0;
		var checksum = 0;
		foreach ( var mc in mapMeshes )
		{
			if ( CutMapMesh( mc, shape, cutterWorld ) ) cutCount++;
			checksum += CountFaces( mc.Mesh ) * 31 + CountVertices( mc.Mesh );
		}
		foreach ( var mc in craterMeshes )
			CutCrater( mc, shape, cutterWorld );
		var cutMs = timer * 1000f;

		// 3. Host: line the hole wherever it went into something solid.
		var craterFaces = crater is null ? 0 : crater.Faces.Count;
		if ( craterFaces > 0 ) SpawnCrater( BuildCraterMesh( crater, cutterWorld, material ), cutterWorld );

		WakePhysics( position, radius * 2f );

		Log.Info( $"WorldDestruction: blast {id} at {position} r={radius:0}: cut {cutCount} map meshes (checksum {checksum}), {craterMeshes.Count} craters, new crater {craterFaces} faces" );
		LastTimings = $"gather {gatherMs:0.0}ms, plan {planMs - gatherMs:0.0}ms, cut {cutMs - planMs:0.0}ms ({cutCount}/{mapMeshes.Count} map meshes, {craterMeshes.Count} craters), crater {timer * 1000f - cutMs:0.0}ms";
	}

	//
	// Bullet holes
	//
	// Each bullet makes its own small hole. The engine's boolean isn't used for these: it merges a wall's faces
	// into one big polygon, and gets slower and less reliable with every hole in it. Instead only the faces the
	// hole lands on are clipped, in 2D in their own plane (DestructionPolygon), into convex pieces kept to a
	// 16-unit grid near the hole - so a hole only ever touches a few small pieces, however many holes are around
	// it, and two holes only join where they really overlap. Then the hole is lined: a tube through a thin skin
	// (with the skin's back face cut too), or a shallow pit in anything solid.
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
				if ( mc.Tags.Has( "world" ) && !mc.Tags.Has( CraterTag ) && !mc.HideInGame ) _watched.Add( mc.GameObject );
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
		var hit = Scene.Trace.Ray( position + normal * 3f, position - normal * 6f ).WithTag( "world" ).WithoutTags( "clipping", CraterTag ).Run();
		var target = hit.Hit ? hit.GameObject?.GetComponent<MeshComponent>() : null;
		if ( !target.IsValid() || target.Mesh is null ) return;
		position = hit.HitPosition;
		normal = hit.Normal;

		var faces = CountFaces( target.Mesh );
		if ( !_baseFaces.ContainsKey( target ) ) _baseFaces[target] = faces;
		if ( faces > _baseFaces[target] + HoleFaceBudget ) return;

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
		var back = Scene.Trace.Ray( position - normal * reach, position - normal * 0.5f ).WithAnyTags( "world", DestructionInsideTest.GroundTag ).WithoutTags( "clipping", CraterTag ).Run();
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
		var u = Vector3.Cross( n, MathF.Abs( n.z ) < 0.9f ? Vector3.Up : Vector3.Forward ).Normal;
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
		var hit = Scene.Trace.Ray( position + n * 2f, position - n * (depth + 2f) ).WithTag( "world" ).WithoutTags( "clipping", CraterTag ).Run();
		var target = hit.Hit ? hit.GameObject?.GetComponent<MeshComponent>() : null;
		if ( !target.IsValid() || target.Mesh is null || target.Tags.Has( CraterTag ) )
		{
			target = null;
			foreach ( var go in Scene.FindInPhysics( new Sphere( position - n * depth * 0.5f, radius + depth * 0.5f + 2f ) ) )
			{
				var mc = go.GetComponent<MeshComponent>();
				if ( !mc.IsValid() || mc.Mesh is null || !mc.Tags.Has( "world" ) || mc.Tags.Has( CraterTag ) ) continue;
				if ( target is null || string.CompareOrdinal( mc.GameObject.Id.ToString(), target.GameObject.Id.ToString() ) < 0 ) target = mc;
			}
			if ( target is null ) return;
		}
		var material = DestructionInsideTest.MaterialNear( target, position );

		// Which edges of the rim have surface just outside them. The rest open onto an older hole or past the
		// surface's edge, and get no lining.
		var lined = new bool[HoleSides];
		for ( int i = 0; i < HoleSides; i++ )
		{
			var mid = (hole[i] + hole[(i + 1) % HoleSides]) * 0.5f;
			var probe = To3D( mid + (mid - centre).Normal * 0.4f, origin, u, v );
			lined[i] = Scene.Trace.Ray( probe + n * 0.5f, probe - n * 0.5f ).WithTag( "world" ).WithoutTags( "clipping", CraterTag ).Run().Hit;
		}

		// Every face parallel to the surface within the hole's depth gets the hole: the surface, its back when
		// the hole goes through, and anything layered in between (a brick skin on a concrete wall)
		var touched = new List<MeshComponent>();
		ClipSurface( position, n, u, v, origin, hole, depth, touched );

		AddHoleLining( target, hole, lined, centre, origin, u, v, n, through, depth, material );
		if ( !touched.Contains( target ) ) touched.Add( target );

		foreach ( var mc in touched ) Refresh( mc );
		LastTimings = $"bullet hole r={radius:0.0} {(through ? "through" : "pit")} {depth:0.0}: {touched.Count} meshes, {timer * 1000f:0.0} ms";
	}

	static Vector2 To2D( Vector3 p, Vector3 origin, Vector3 u, Vector3 v ) => new Vector2( Vector3.Dot( p - origin, u ), Vector3.Dot( p - origin, v ) );
	static Vector3 To3D( Vector2 p, Vector3 origin, Vector3 u, Vector3 v ) => origin + u * p.x + v * p.y;

	/// <summary>
	/// Cut the hole out of every map face parallel to the surface, facing either way, from the surface down to
	/// <paramref name="depth"/> behind it. Faces at an angle that lie wholly inside the hole are the lining of an
	/// older hole this one swallows, and go.
	/// </summary>
	void ClipSurface( Vector3 planePoint, Vector3 n, Vector3 u, Vector3 v, Vector3 origin, Vector2[] hole, float depth, List<MeshComponent> touched )
	{
		var holeMin = DestructionPolygon.Min( hole );
		var holeMax = DestructionPolygon.Max( hole );
		var blockMin = new Vector2( MathF.Floor( holeMin.x / CellSize ) * CellSize, MathF.Floor( holeMin.y / CellSize ) * CellSize );
		var blockMax = new Vector2( MathF.Ceiling( holeMax.x / CellSize ) * CellSize, MathF.Ceiling( holeMax.y / CellSize ) * CellSize );
		var reach = (holeMax - holeMin).Length * 0.5f + depth * 0.5f + 2f;
		var liningDepth = depth + 0.5f;

		var meshes = new List<MeshComponent>();
		foreach ( var go in Scene.FindInPhysics( new Sphere( planePoint - n * depth * 0.5f, reach ) ) )
		{
			var mc = go.GetComponent<MeshComponent>();
			if ( !mc.IsValid() || !mc.Enabled || mc.Mesh is null || !mc.Tags.Has( "world" ) || mc.Tags.Has( CraterTag ) ) continue;
			if ( !meshes.Contains( mc ) ) meshes.Add( mc );
		}

		foreach ( var mc in meshes )
		{
			var mesh = mc.Mesh;
			var tx = mc.WorldTransform;

			var pieces = new List<Vector2[]>();
			var pieceMaterials = new List<Material>();
			var pieceMaps = new List<Vector3[]>();
			var pieceOffsets = new List<float>();
			var pieceFlipped = new List<bool>();
			var removing = 0;

			foreach ( var face in mesh.FaceHandles )
			{
				// Anywhere near the hole's depth? A face's centre says no for most in one call.
				var off = Vector3.Dot( tx.PointToWorld( mesh.GetFaceCenter( face ) ) - planePoint, n );
				if ( off > 0.05f || off < -liningDepth - 0.05f ) continue;

				// Its corners: how far behind the surface each is, and where in the plane
				var verts = mesh.GetFaceVertices( face );
				var poly = new Vector2[verts.Length];
				var nearest = float.MinValue;
				var furthest = float.MaxValue;
				for ( int i = 0; i < verts.Length; i++ )
				{
					var w = tx.PointToWorld( mesh.GetVertexPosition( verts[i] ) );
					var d = Vector3.Dot( w - planePoint, n );
					nearest = MathF.Max( nearest, d );
					furthest = MathF.Min( furthest, d );
					poly[i] = To2D( w, origin, u, v );
				}
				if ( poly.Length < 3 ) continue;

				var parallel = nearest - furthest < 0.05f;
				if ( !parallel )
				{
					// At an angle: the lining of an older hole, if it lies wholly inside this one
					if ( nearest > 0.05f || furthest < -liningDepth - 0.05f ) continue;
					var swallowed = true;
					foreach ( var q in poly )
					{
						if ( !DestructionPolygon.Contains( hole, q, -0.05f ) ) { swallowed = false; break; }
					}
					if ( !swallowed ) continue;

					if ( removing == 0 ) RememberOriginal( mc );
					mesh.SetFaceHidden( face, true );
					removing++;
					continue;
				}

				// Parallel, and within the hole's depth?
				if ( nearest > 0.05f || furthest < -depth - 0.05f ) continue;

				var faceMin = DestructionPolygon.Min( poly );
				var faceMax = DestructionPolygon.Max( poly );
				if ( faceMax.x < holeMin.x || faceMax.y < holeMin.y || faceMin.x > holeMax.x || faceMin.y > holeMax.y ) continue;

				// Texture mapping first, from the corners in the face's own order
				var map = FitTextureMap( poly, mesh.GetFaceTextureCoords( face ) );
				var material = mesh.GetFaceMaterial( face );

				// Faces looking the other way (the back of a wall) are clockwise here: clip them turned round
				var flipped = DestructionPolygon.Area2( poly ) < 0f;
				if ( flipped ) Array.Reverse( poly );

				// Convex pieces to clip: the face itself, or its triangles when it isn't convex
				var subjects = new List<Vector2[]>();
				if ( DestructionPolygon.IsConvex( poly ) ) subjects.Add( poly );
				else
				{
					var tris = new List<Vector3>();
					mesh.AppendFaceVertices( face, tx, tris );
					for ( int i = 0; i + 2 < tris.Count; i += 3 )
					{
						var t = new Vector2[] { To2D( tris[i], origin, u, v ), To2D( tris[i + 1], origin, u, v ), To2D( tris[i + 2], origin, u, v ) };
						if ( DestructionPolygon.Area2( t ) < 0f ) Array.Reverse( t );
						subjects.Add( t );
					}
				}

				var overlaps = false;
				foreach ( var sub in subjects ) overlaps |= DestructionPolygon.Overlaps( sub, hole );
				if ( !overlaps ) continue;

				var offset = (nearest + furthest) * 0.5f;
				foreach ( var sub in subjects )
				{
					var cut = new List<Vector2[]>();
					CutSubject( sub, hole, blockMin, blockMax, cut );
					foreach ( var piece in cut )
					{
						pieces.Add( piece );
						pieceMaterials.Add( material );
						pieceMaps.Add( map );
						pieceOffsets.Add( offset );
						pieceFlipped.Add( flipped );
					}
				}

				if ( removing == 0 ) RememberOriginal( mc );
				mesh.SetFaceHidden( face, true );
				removing++;
			}

			if ( removing == 0 ) continue;

			mesh.RemoveFaces( mesh.FaceHandles.Where( f => mesh.IsFaceHidden( f ) ).ToArray() );
			mesh.RemoveBadGeometry();

			for ( int i = 0; i < pieces.Count; i++ )
				AddPiece( mesh, tx, pieces[i], origin + n * pieceOffsets[i], u, v, pieceMaterials[i], pieceMaps[i], pieceFlipped[i] );

			if ( !touched.Contains( mc ) ) touched.Add( mc );
		}
	}

	/// <summary>
	/// One convex piece of a face minus the hole. Pieces bigger than a grid cell are first cut down: the part
	/// inside the block of cells around the hole is split cell by cell, the rest is kept whole. That keeps the
	/// pieces near holes small, so later holes nearby only ever touch a few of them.
	/// </summary>
	static void CutSubject( Vector2[] subject, Vector2[] hole, Vector2 blockMin, Vector2 blockMax, List<Vector2[]> output )
	{
		if ( !DestructionPolygon.Overlaps( subject, hole ) )
		{
			output.Add( subject );
			return;
		}

		var min = DestructionPolygon.Min( subject );
		var max = DestructionPolygon.Max( subject );
		var small = MathF.Floor( min.x / CellSize ) == MathF.Floor( (max.x - 0.01f) / CellSize )
			&& MathF.Floor( min.y / CellSize ) == MathF.Floor( (max.y - 0.01f) / CellSize );
		if ( small )
		{
			output.AddRange( DestructionPolygon.Subtract( subject, hole ) );
			return;
		}

		// Outside the block: kept as it is
		output.AddRange( DestructionPolygon.Subtract( subject, DestructionPolygon.Box( blockMin, blockMax ) ) );

		// Inside it: cell by cell
		var inside = DestructionPolygon.ClipToBox( subject, blockMin, blockMax );
		if ( inside.Length < 3 ) return;
		for ( var x = blockMin.x; x < blockMax.x - 0.01f; x += CellSize )
		{
			for ( var y = blockMin.y; y < blockMax.y - 0.01f; y += CellSize )
			{
				var cell = DestructionPolygon.ClipToBox( inside, new Vector2( x, y ), new Vector2( x + CellSize, y + CellSize ) );
				if ( cell.Length < 3 || DestructionPolygon.Area2( cell ) < DestructionPolygon.MinArea ) continue;

				if ( DestructionPolygon.Overlaps( cell, hole ) ) output.AddRange( DestructionPolygon.Subtract( cell, hole ) );
				else output.Add( cell );
			}
		}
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
	/// Add one piece of a face back into the mesh, textured like the face it came from. The origin is the
	/// face's own plane, which can lie behind the surface the hole was made in.
	/// </summary>
	static void AddPiece( PolygonMesh mesh, Transform tx, Vector2[] piece, Vector3 origin, Vector3 u, Vector3 v, Material material, Vector3[] map, bool flipped )
	{
		// Pieces of a face looking the other way go back in turned round again
		if ( flipped )
		{
			var turned = new Vector2[piece.Length];
			for ( int i = 0; i < piece.Length; i++ ) turned[i] = piece[piece.Length - 1 - i];
			piece = turned;
		}

		var local = new Vector3[piece.Length];
		for ( int i = 0; i < piece.Length; i++ ) local[i] = tx.PointToLocal( To3D( piece[i], origin, u, v ) );
		var h = mesh.AddVertices( local );

		// Quads stay quads, anything else is a fan of triangles (pieces are convex)
		var quad = piece.Length == 4;
		var count = quad ? 1 : piece.Length - 2;
		for ( int k = 0; k < count; k++ )
		{
			var b = quad ? 1 : k + 1;
			var c = quad ? 2 : k + 2;
			var face = quad ? mesh.AddFace( h[0], h[1], h[2], h[3] ) : mesh.AddFace( h[0], h[b], h[c] );
			if ( material is not null ) mesh.SetFaceMaterial( face, material );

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
	}

	static Vector2 MapTexture( Vector3[] map, Vector2 p ) => new Vector2( map[0].x * p.x + map[0].y * p.y + map[0].z, map[1].x * p.x + map[1].y * p.y + map[1].z );

	/// <summary>
	/// The inside of a bullet hole, added to the mesh that was hit: a tube through a skin, or a shallow pit.
	/// A tube only goes along the edges of the rim with surface next to them - elsewhere it would stand in an
	/// older hole. A pit always gets all of its lining: where it overlaps another pit their linings cross,
	/// which reads as a ridge, rather than leaving a gap.
	/// </summary>
	static void AddHoleLining( MeshComponent mc, Vector2[] hole, bool[] lined, Vector2 centre, Vector3 origin, Vector3 u, Vector3 v, Vector3 n, bool through, float depth, Material material )
	{
		var mesh = mc.Mesh;
		var tx = mc.WorldTransform;
		var axis = To3D( centre, origin, u, v );

		for ( int i = 0; i < hole.Length; i++ )
		{
			if ( through && !lined[i] ) continue;

			var a = To3D( hole[i], origin, u, v );
			var b = To3D( hole[(i + 1) % hole.Length], origin, u, v );

			if ( through )
			{
				var inward = axis - (a + b) * 0.5f;
				AddLiningFace( mesh, tx, new Vector3[] { a, b, b - n * depth, a - n * depth }, inward, material );
				continue;
			}

			// A pit: rim, a ring part way down and in, and the bottom
			var ai = axis + (a - axis) * 0.55f - n * depth * 0.75f;
			var bi = axis + (b - axis) * 0.55f - n * depth * 0.75f;
			var bottom = axis - n * depth;
			AddLiningFace( mesh, tx, new Vector3[] { a, b, bi, ai }, n, material );
			AddLiningFace( mesh, tx, new Vector3[] { ai, bi, bottom }, n, material );
		}
	}

	/// <summary>
	/// Add a face, wound so it faces roughly towards <paramref name="facing"/>.
	/// </summary>
	static void AddLiningFace( PolygonMesh mesh, Transform tx, Vector3[] corners, Vector3 facing, Material material )
	{
		var normal = Vector3.Cross( corners[1] - corners[0], corners[2] - corners[0] );
		if ( Vector3.Dot( normal, facing ) < 0f ) Array.Reverse( corners );

		var local = new Vector3[corners.Length];
		for ( int i = 0; i < corners.Length; i++ ) local[i] = tx.PointToLocal( corners[i] );
		var h = mesh.AddVertices( local );

		var face = corners.Length == 4 ? mesh.AddFace( h[0], h[1], h[2], h[3] ) : mesh.AddFace( h[0], h[1], h[2] );
		if ( material is not null ) mesh.SetFaceMaterial( face, material );
		mesh.TextureAlignToGrid( tx, face );
		foreach ( var he in mesh.GetFaceEdges( face ) ) mesh.SetVertexColor( he, HoleShade[0] );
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
		var tr = Scene.Trace.Ray( from, from + heading * reach ).WithTag( "world" ).WithoutTags( "clipping", CraterTag ).Run();
		if ( !tr.Hit ) return;

		_nextCrash[key] = Time.Now + 0.4f;

		var size = MathX.Remap( speed, CrashSpeed, BigCrashSpeed, 14f, 56f );
		RequestBlast( tr.HitPosition - tr.Normal * size * 0.35f, size );
	}

	/// <summary>
	/// Cut one of the map's meshes and rebuild it. False if the blast didn't touch it.
	/// </summary>
	bool CutMapMesh( MeshComponent mc, DestructionBlastShape shape, Transform cutterWorld )
	{
		RememberOriginal( mc );

		// The engine's boolean can quietly drop a whole face when one is already full of holes. Check that
		// no more went than the shape could have taken, and undo the cut if it did. It does the same on
		// every machine, so they all undo it.
		var before = Json.Serialize( mc.Mesh );
		var areaBefore = SurfaceArea( mc );
		if ( !CutMesh( mc.Mesh, shape, mc.WorldTransform.ToLocal( cutterWorld ) ) ) return false;

		// Only a rebuilt mesh can be measured: that's what's actually drawn
		Refresh( mc );
		if ( areaBefore - SurfaceArea( mc ) > MaxLoss( shape ) )
		{
			mc.Mesh = Json.Deserialize<PolygonMesh>( before );
			Refresh( mc );
			Log.Warning( $"WorldDestruction: undid a cut in {mc.GameObject.Name} that lost geometry outside the hole" );
			return false;
		}
		return true;
	}

	/// <summary>
	/// The most surface a cut by this shape can remove: generously, all of its own surface area twice over.
	/// </summary>
	static float MaxLoss( DestructionBlastShape shape )
	{
		var r = shape.OuterRadius;
		return 8f * MathF.PI * r * r + 64f;
	}

	/// <summary>
	/// The total area of a mesh's drawn triangles. Only meaningful once the mesh has been rebuilt - an edited
	/// mesh reports nothing until then.
	/// </summary>
	static float SurfaceArea( MeshComponent mc )
	{
		var tris = new List<Vector3>();
		foreach ( var face in mc.Mesh.FaceHandles )
			mc.Mesh.AppendFaceVertices( face, mc.WorldTransform, tris );

		var area = 0f;
		for ( int i = 0; i + 2 < tris.Count; i += 3 )
			area += Vector3.Cross( tris[i + 1] - tris[i], tris[i + 2] - tris[i] ).Length * 0.5f;
		return area;
	}

	/// <summary>
	/// Host: keep a map mesh as the map had it before its first cut, so a cleanup can put it back.
	/// </summary>
	void RememberOriginal( MeshComponent mc )
	{
		if ( Networking.IsHost && !_originals.ContainsKey( mc ) ) _originals[mc] = Json.Serialize( mc.Mesh );
	}

	/// <summary>
	/// Host: cut an earlier crater. Clients never edit craters, so it's replaced with a new network object
	/// rather than changed in place.
	/// </summary>
	void CutCrater( MeshComponent mc, DestructionBlastShape shape, Transform cutterWorld )
	{
		var mesh = mc.Mesh;
		var transform = mc.WorldTransform;
		if ( !CutMesh( mesh, shape, transform.ToLocal( cutterWorld ) ) ) return;

		var old = mc.GameObject;
		_craters.Remove( old );
		old.Destroy();

		if ( CountFaces( mesh ) > 0 ) SpawnCrater( mesh, transform );
	}

	/// <summary>
	/// Subtract the blast shape from a mesh, leaving a hole and no inside. False if it didn't touch it.
	/// </summary>
	static bool CutMesh( PolygonMesh mesh, DestructionBlastShape shape, Transform cutterLocal )
	{
		var facesBefore = CountFaces( mesh );
		var vertsBefore = CountVertices( mesh );

		mesh.PerformBoolean( shape.Mesh, cutterLocal, PolygonMesh.BooleanOperation.Subtract );

		// Faces the boolean made from the blast shape. For an open shell it can't tell which of them are
		// inside, so they all go and the crater replaces them. (Scripts can't make lists of face handles, so
		// they're flagged hidden and then collected in one go.)
		// Most faces are nowhere near the shape: a distance check against its outer radius skips them cheaply
		var centre = cutterLocal.Position;
		var reach = shape.OuterRadius * 1.05f;
		var reachSquared = reach * reach;

		var removing = 0;
		foreach ( var face in mesh.FaceHandles )
		{
			if ( mesh.GetFaceCenter( face ).DistanceSquared( centre ) > reachSquared ) continue;
			if ( !shape.IsNearSurface( cutterLocal.PointToLocal( mesh.GetFaceCenter( face ) ) ) ) continue;

			var onSurface = true;
			foreach ( var v in mesh.GetFaceVertices( face ) )
			{
				if ( !shape.IsOnSurface( cutterLocal.PointToLocal( mesh.GetVertexPosition( v ) ) ) )
				{
					onSurface = false;
					break;
				}
			}
			if ( !onSurface ) continue;
			mesh.SetFaceHidden( face, true );
			removing++;
		}

		if ( removing > 0 )
		{
			var fromCutter = mesh.FaceHandles.Where( f => mesh.IsFaceHidden( f ) ).ToArray();
			mesh.RemoveFaces( fromCutter );
			mesh.RemoveBadGeometry();
		}

		return CountFaces( mesh ) != facesBefore || CountVertices( mesh ) != vertsBefore;
	}

	// Counted by LINQ rather than a loop here: script loops are slow, LINQ runs natively.
	static int CountFaces( PolygonMesh mesh ) => mesh.FaceHandles.Count();
	static int CountVertices( PolygonMesh mesh ) => mesh.VertexHandles.Count();

	/// <summary>
	/// Host: put a crater mesh in the world and send it to everyone, including anyone who joins later.
	/// </summary>
	void SpawnCrater( PolygonMesh mesh, Transform transform )
	{
		var go = new GameObject( true, "crater" );
		go.Flags |= GameObjectFlags.NotSaved;
		go.Tags.Add( "world" );
		go.Tags.Add( CraterTag );
		go.WorldTransform = transform;

		var mc = go.AddComponent<MeshComponent>( false );
		mc.Collision = MeshComponent.CollisionType.Mesh;
		mc.SmoothingAngle = 50f;
		mc.Mesh = mesh;
		mc.Enabled = true;

		go.NetworkSpawn();
		_craters.Add( go );
	}

	static PolygonMesh BuildCraterMesh( DestructionCrater crater, Transform cutterWorld, Material material )
	{
		var mesh = new PolygonMesh();
		var handles = mesh.AddVertices( crater.Points.ToArray() );
		foreach ( var p in crater.Faces )
		{
			// Quads stay quads. Anything else is convex, so a fan of triangles covers it.
			if ( p.Length == 4 )
			{
				var quad = mesh.AddFace( handles[p[0]], handles[p[1]], handles[p[2]], handles[p[3]] );
				if ( material is not null ) mesh.SetFaceMaterial( quad, material );
				continue;
			}

			for ( int k = 1; k + 1 < p.Length; k++ )
			{
				var tri = mesh.AddFace( handles[p[0]], handles[p[k]], handles[p[k + 1]] );
				if ( material is not null ) mesh.SetFaceMaterial( tri, material );
			}
		}

		// Drop the corners no face used
		mesh.RemoveBadGeometry();
		mesh.TextureAlignToGrid( cutterWorld );
		return mesh;
	}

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
/// The shape a blast removes: a lumpy, randomly turned ball. Convex, so "how far outside it is this point"
/// is just the largest distance to any of its face planes.
/// </summary>
public sealed class DestructionBlastShape
{
	public PolygonMesh Mesh;
	public Vector3[] Points;
	public List<int[]> Faces;
	Vector3[] _normals;
	float[] _distances;
	Vector3 _scale;

	/// <summary>
	/// Could this point (in the shape's space) be on, or the centre of a face on, the shape's surface? The
	/// surface lies between the ball's inner and outer radius. Cheap, so it's asked first.
	/// </summary>
	public float OuterRadius => MathF.Max( _scale.x, MathF.Max( _scale.y, _scale.z ) );

	public bool IsNearSurface( Vector3 p )
	{
		var r = new Vector3( p.x / _scale.x, p.y / _scale.y, p.z / _scale.z ).Length;
		return r <= 1.01f && r >= 0.85f;
	}

	/// <summary>
	/// Is this point (in the shape's space) inside the shape, clear of its surface?
	/// </summary>
	public bool Contains( Vector3 p )
	{
		var d = float.MinValue;
		for ( int i = 0; i < _normals.Length; i++ ) d = MathF.Max( d, Vector3.Dot( _normals[i], p ) - _distances[i] );
		return d < -0.05f;
	}

	/// <summary>
	/// Is this point (in the shape's space) on the shape's surface?
	/// </summary>
	public bool IsOnSurface( Vector3 p )
	{
		if ( !IsNearSurface( p ) ) return false;

		var d = float.MinValue;
		for ( int i = 0; i < _normals.Length; i++ ) d = MathF.Max( d, Vector3.Dot( _normals[i], p ) - _distances[i] );
		return MathF.Abs( d ) < 0.05f;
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
		var distances = new float[faces.Count];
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
			n = n.Normal;
			normals[k] = n;
			distances[k] = Vector3.Dot( n, points[faces[k][0]] );
		}

		var pointArray = new Vector3[points.Count];
		for ( int i = 0; i < pointArray.Length; i++ ) pointArray[i] = points[i];

		var mesh = new PolygonMesh();
		var handles = mesh.AddVertices( pointArray );
		foreach ( var f in faces )
		{
			if ( f.Length == 3 ) mesh.AddFace( handles[f[0]], handles[f[1]], handles[f[2]] );
			else mesh.AddFace( handles[f[0]], handles[f[1]], handles[f[2]], handles[f[3]] );
		}

		return new DestructionBlastShape { Mesh = mesh, Points = pointArray, Faces = faces, _normals = normals, _distances = distances, _scale = scale };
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
	/// The material of whatever most of the rim cut through - the floor you blasted, not the wall beside it.
	/// </summary>
	public Material SurfaceMaterial()
	{
		MeshComponent best = null;
		var most = 0;
		foreach ( var entry in _surfaceHits )
		{
			if ( entry.Value <= most || !entry.Key.IsValid() ) continue;
			most = entry.Value;
			best = entry.Key;
		}
		return best is null ? null : DestructionInsideTest.MaterialNear( best, _surfacePoints[best] / most );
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
		if ( mc.IsValid() && !mc.Tags.Has( WorldDestruction.CraterTag ) )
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

	static readonly Vector3[] Directions =
	{
		Vector3.Up, Vector3.Down, Vector3.Forward, Vector3.Backward, Vector3.Left, Vector3.Right,
		new Vector3( 0.577f, 0.577f, 0.577f ), new Vector3( -0.577f, 0.577f, 0.577f ), new Vector3( 0.577f, -0.577f, 0.577f ), new Vector3( -0.577f, -0.577f, 0.577f ),
		new Vector3( 0.577f, 0.577f, -0.577f ), new Vector3( -0.577f, 0.577f, -0.577f ), new Vector3( 0.577f, -0.577f, -0.577f ), new Vector3( -0.577f, -0.577f, -0.577f ),
	};

	public bool IsInside( Vector3 point )
	{
		if ( IsUnderground( point ) ) return true;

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
		if ( !above.Hit || above.Normal.z < 0.5f ) return false;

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
		return Scene.Trace.Ray( from, to ).WithAnyTags( "world", GroundTag ).WithoutTags( "clipping" ).Run();
	}

	/// <summary>
	/// The material of the map surface nearest a point, so a crater matches what it was blasted into.
	/// Traces come in towards the point from around it, since a blast centre often sits right on a surface.
	/// </summary>
	public Material NearestMaterial( Vector3 point, float range )
	{
		var bestDistance = float.MaxValue;
		var bestPosition = Vector3.Zero;
		MeshComponent bestMesh = null;

		foreach ( var dir in Directions )
		{
			var tr = Trace( point + dir * range, point );
			if ( !tr.Hit ) continue;

			var distance = tr.HitPosition.Distance( point );
			if ( distance >= bestDistance ) continue;

			var mc = tr.GameObject?.GetComponent<MeshComponent>();
			if ( !mc.IsValid() || mc.Mesh is null ) continue;

			bestDistance = distance;
			bestPosition = tr.HitPosition;
			bestMesh = mc;
		}

		return bestMesh is null ? null : MaterialNear( bestMesh, bestPosition );
	}

	/// <summary>
	/// The material of the face of this mesh closest to a point.
	/// </summary>
	public static Material MaterialNear( MeshComponent mc, Vector3 point )
	{
		var mesh = mc.Mesh;
		var tris = new List<Vector3>();
		Material best = null;
		var bestDistance = float.MaxValue;
		foreach ( var face in mesh.FaceHandles )
		{
			if ( mesh.IsFaceHidden( face ) ) continue;
			var material = mesh.GetFaceMaterial( face );
			if ( material is null ) continue;

			tris.Clear();
			mesh.AppendFaceVertices( face, mc.WorldTransform, tris );
			for ( int i = 0; i + 2 < tris.Count; i += 3 )
			{
				var d = DistanceToTriangle( point, tris[i], tris[i + 1], tris[i + 2] );
				if ( d >= bestDistance ) continue;
				bestDistance = d;
				best = material;
			}
		}
		return best;
	}

	static float DistanceToTriangle( Vector3 p, Vector3 a, Vector3 b, Vector3 c )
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
