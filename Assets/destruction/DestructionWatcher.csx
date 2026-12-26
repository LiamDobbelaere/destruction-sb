//
// Finds out what every weapon does to the map, whoever made it.
//
// There's no event for "something hit the map" or "something blew up": the sandbox has one for its own explosions, and
// that's all. A mounted game's weapons and most bomb addons do their damage themselves. What they do have in common is
// how: they look for whatever is around the blast and hurt it. So the host keeps invisible things to hurt - probes -
// next to everything that might explode, and learns from the damage they get where the blast was and how big. Some bombs
// (GBombs, HBombs) only push things. A probe feels that too, but so it does wind and tornadoes, so that only counts when
// the bomb next to it is suddenly gone.
//
// Shots are found in three ways. Most guns leave a mark on the map, which WorldDestruction looks for. For one that doesn't
// (Quake's), the weapon tells everyone it fired, and the host works out itself what it was aimed at. And something that
// flies into the map and is gone (a nail, a bolt) hit it there.
//
// Host only. The probes aren't networked, and nothing collides with them. A blast only finds what's solid, though, so a trace
// that doesn't leave anything out can hit one. That's why they're tiny, and kept out of the way: behind what's flying
// (which looks ahead of itself for something to hit) and next to what isn't.
//

/// <summary>
/// Sits on a weapon and remembers when it fires.
/// </summary>
public sealed class DestructionEar : Component, BaseCombatWeapon.IEvents
{
	public List<BaseCombatWeapon> Fired { get; set; }

	public void OnWeaponEvent( BaseCombatWeapon weapon, string name )
	{
		if ( name == "attack" && weapon.IsValid() && weapon.GameObject == GameObject ) Fired?.Add( weapon );
	}
}

public sealed class DestructionWatcher
{
	public const string ProbeTag = "destruction_probe";

	/// <summary>Turns the damage of a blast into the size of its hole: 100, a grenade, makes one of 64 units.</summary>
	const float SizeOfDamage = 6.4f;
	/// <summary>The same for how far away it still did damage. (WorldDestruction.ExplosionRadiusScale)</summary>
	const float SizeOfReach = 0.25f;
	const float BiggestBlast = 128f;
	/// <summary>Weaker than this isn't a blast: fire, gas and so on.</summary>
	const float LeastDamage = 12f;

	/// <summary>The most probes for things that look like they explode, and for anything else.</summary>
	const int MostExplosive = 64;
	const int MostOthers = 32;
	/// <summary>How long a probe stays where something was when that's gone, in seconds: some blasts take their time.</summary>
	const float Linger = 3f;
	/// <summary>A blast finds one of any size. The physgun and such only find it if it's big enough to aim at.</summary>
	const float ProbeRadius = 0.1f;
	/// <summary>Faster than this is flying.</summary>
	const float FlySpeed = 200f;
	/// <summary>Turns how hard a probe was pushed, in units a second, into damage: 500 is a grenade.</summary>
	const float DamageOfPush = 0.2f;
	/// <summary>How long to add that up for, in seconds: a shock wave pushes again and again, a bigger one more often.</summary>
	const float PushTime = 0.15f;

	readonly Scene _scene;

	/// <summary>The blasts and shots found by the last update, for WorldDestruction to make holes of.</summary>
	public readonly List<Vector3> Blasts = new();
	public readonly List<float> BlastSizes = new();
	public readonly List<Vector3> Shots = new();
	public readonly List<Vector3> ShotNormals = new();
	public readonly List<string> ShotMarks = new();

	// The probes, as parallel lists: what each is next to (nothing for one that's lingering), and how that's moving
	readonly List<GameObject> _probes = new();
	readonly List<GameObject> _targets = new();
	readonly List<Vector3> _places = new();
	readonly List<Vector3> _speeds = new();
	/// <summary>When it was last seen moving.</summary>
	readonly List<float> _moved = new();
	/// <summary>How it was flying, and when: it slows down before it's gone, or is put back a little.</summary>
	readonly List<Vector3> _flight = new();
	readonly List<float> _flew = new();
	readonly List<float> _gone = new();
	readonly List<bool> _explosive = new();
	/// <summary>How far its own settings say it reaches, or 0.</summary>
	readonly List<float> _radius = new();
	readonly List<float> _push = new();
	/// <summary>Where the probe itself belongs.</summary>
	readonly List<Vector3> _held = new();
	readonly List<float> _pushed = new();
	/// <summary>When the probe was last hurt.</summary>
	readonly List<float> _hurtAt = new();
	int _look;
	readonly List<bool> _solid = new();
	int _next;

	// One more for each player, on what they're aiming at: some weapons blow up what they hit without anything flying there
	readonly Dictionary<PlayerController, GameObject> _aims = new();

	// What the probes were hurt by since the last update
	readonly List<Vector3> _hurtFrom = new();
	readonly List<float> _hurtDamage = new();
	readonly List<float> _hurtReach = new();

	// The blasts of the last few seconds
	readonly List<Vector3> _pastAt = new();
	readonly List<float> _pastSize = new();
	readonly List<float> _pastTime = new();
	readonly List<bool> _pastExact = new();

	// Objects at the top of the scene: as they were at the last update, and the ones that are new since
	readonly HashSet<GameObject> _roots = new();
	readonly HashSet<GameObject> _newRoots = new();
	bool _seenRoots;

	// Weapons that listen, and what they've fired that's still to be looked at
	readonly List<BaseCombatWeapon> _fired = new();
	readonly HashSet<BaseCombatWeapon> _heard = new();
	readonly List<BaseCombatWeapon> _shotWeapon = new();
	readonly List<Vector3> _shotFrom = new();
	readonly List<Vector3> _shotWay = new();
	readonly List<float> _shotTime = new();
	float _nextEars;

	// Marks on the map and things launched lately: a shot that has one of those needs nothing more
	readonly List<Vector3> _lateAt = new();
	readonly List<float> _lateTime = new();

	// Where something flew into the map and was gone, unless it turns out to have blown up
	readonly List<Vector3> _hitAt = new();
	readonly List<Vector3> _hitNormal = new();
	readonly List<float> _hitTime = new();

	public DestructionWatcher( Scene scene )
	{
		_scene = scene;
	}

	/// <summary>How many probes there are, for tests.</summary>
	public int Count => _probes.Count + _aims.Count;

	/// <summary>For tests: what the last blasts were worked out from.</summary>
	public string LastBlast = "";

	/// <summary>
	/// A blast that's known already, from the sandbox's own event: whatever the probes say about it is no news.
	/// </summary>
	public void NoteBlast( Vector3 position, float size ) => Remember( position, size, true );

	/// <summary>
	/// A shot left a mark here.
	/// </summary>
	public void NoteMark( Vector3 position )
	{
		_lateAt.Add( position );
		_lateTime.Add( Time.Now );
	}

	/// <summary>
	/// Destruction is off: nothing to watch.
	/// </summary>
	public void Stop()
	{
		foreach ( var probe in _probes ) if ( probe.IsValid() ) probe.Destroy();
		foreach ( var probe in _aims.Values ) if ( probe.IsValid() ) probe.Destroy();
		_probes.Clear(); _targets.Clear(); _places.Clear(); _speeds.Clear(); _moved.Clear(); _flight.Clear(); _flew.Clear(); _gone.Clear(); _explosive.Clear(); _solid.Clear(); _push.Clear(); _pushed.Clear(); _hurtAt.Clear(); _held.Clear(); _radius.Clear();
		_aims.Clear();
		_hurtFrom.Clear(); _hurtDamage.Clear(); _hurtReach.Clear();
		_roots.Clear();
		_seenRoots = false;
		// (Or what's fired while this is off would all hit the map at once when it's switched on again)
		foreach ( var weapon in _scene.GetAllComponents<BaseCombatWeapon>() )
		{
			if ( !weapon.IsValid() ) continue;
			var ear = weapon.GetComponent<DestructionEar>();
			if ( ear.IsValid() ) ear.Destroy();
		}
		_heard.Clear();
		_nextEars = 0f;
		_fired.Clear();
		_shotWeapon.Clear(); _shotFrom.Clear(); _shotWay.Clear(); _shotTime.Clear();
		_hitAt.Clear(); _hitNormal.Clear(); _hitTime.Clear();
	}

	public void Update()
	{
		Blasts.Clear(); BlastSizes.Clear();
		Shots.Clear(); ShotNormals.Clear(); ShotMarks.Clear();

		FindBlasts();
		FindNew();
		Follow();
		FollowAims();
		FindWeapons();
		TakeShots();
		FindShots();
		FindHits();
		Forget();
	}

	//
	// Probes
	//

	GameObject MakeProbe( Vector3 position )
	{
		var go = new GameObject( false, "destruction probe" );
		go.NetworkMode = NetworkMode.Never;
		go.Flags = GameObjectFlags.NotSaved | GameObjectFlags.Hidden;
		// (Nothing collides with "noclip", so it can't set off a mine or a trigger of the map either. Shots and lines of
		// sight leave out "trigger" and "debris".)
		go.Tags.Add( ProbeTag );
		go.Tags.Add( "noclip" );
		go.Tags.Add( "trigger" );
		go.Tags.Add( "debris" );
		go.WorldPosition = position;
		var body = go.AddComponent<Rigidbody>();
		body.Gravity = false;
		// (Like a crate. One this small would weigh next to nothing, and be blown to the moon.)
		body.MassOverride = 50f;
		body.EnableImpactDamage = false;
		var ball = go.AddComponent<SphereCollider>();
		ball.Radius = ProbeRadius;
		var prop = go.AddComponent<Prop>();
		prop.Health = Unbreakable;
		Hook( go, prop );
		go.Enabled = true;
		return go;
	}

	/// <summary>Far more than any bomb does. It's set again after every hit.</summary>
	const float Unbreakable = 1000000000f;

	void Hook( GameObject go, Prop prop )
	{
		prop.OnPropTakeDamage = damage => OnHurt( go, prop, damage );
	}

	void OnHurt( GameObject go, Prop prop, DamageInfo damage )
	{
		prop.Health = Unbreakable;
		if ( damage.Damage < LeastDamage || !IsBlast( damage ) ) return;

		// This says more than how hard it was pushed. (Fire doesn't: a big bomb leaves plenty of it for the next one.)
		var i = _probes.IndexOf( go );
		if ( i >= 0 ) _hurtAt[i] = Time.Now;

		// (Not every addon says where its blast is. It's next to one of these, then: the one that's hurt most.)
		var from = damage.Origin;
		if ( from == Vector3.Zero ) from = go.WorldPosition;
		_hurtFrom.Add( from );
		_hurtDamage.Add( damage.Damage );
		_hurtReach.Add( (from - go.WorldPosition).Length );
	}

	/// <summary>
	/// Is this what a blast does? Some don't say anything about it, which is fine too.
	/// </summary>
	static bool IsBlast( DamageInfo damage )
	{
		var tags = damage.Tags;
		if ( tags is null ) return true;
		if ( tags.Has( "explosion" ) || tags.Has( "blast" ) || tags.Has( "explosive" ) || tags.Has( "nuke" ) ) return true;
		foreach ( var tag in tags ) return false;
		return true;
	}

	/// <summary>
	/// What's new at the top of the scene: a rocket, a grenade, a spawned bomb.
	/// </summary>
	void FindNew()
	{
		_newRoots.Clear();
		_newRoots.UnionWith( _scene.Children );
		var count = _newRoots.Count;
		_newRoots.ExceptWith( _roots );
		if ( _newRoots.Count == 0 && count == _roots.Count ) return;

		foreach ( var go in _newRoots ) OnNew( go );
		_roots.Clear();
		_roots.UnionWith( _scene.Children );
		_seenRoots = true;
	}

	void OnNew( GameObject go )
	{
		if ( !go.IsValid() || !go.Active ) return;
		var tags = go.Tags;
		if ( tags.Has( ProbeTag ) || go.Name.StartsWith( "destruction " ) || tags.Has( "player" ) || tags.Has( "npc" ) || tags.Has( "world" ) || tags.Has( "map" ) || tags.Has( "debris" ) || tags.Has( "viewmodel" ) || tags.Has( DestructionCompiledMap.Fallen ) ) return;

		// (Shells and sparks and such are nobody else's business, so they aren't networked)
		if ( !go.Network.Active ) return;
		var solid = go.GetComponent<Rigidbody>().IsValid();
		if ( go.GetComponent<BaseCombatWeapon>().IsValid() || go.GetComponent<MapInstance>().IsValid() ) return;

		if ( _seenRoots )
		{
			_lateAt.Add( go.WorldPosition );
			_lateTime.Add( Time.Now );
		}
		AddProbe( go, solid, LooksExplosive( go ) );
	}

	static readonly string[] Words = new string[] { "bomb", "explo", "nuke", "nuclear", "atom", "warhead", "missile", "rocket", "grenade", "mine", "mortar", "torpedo", "dynamite", "tnt", "c4", "charge", "satchel", "shell", "projectile", "bolt", "plasma", "barrel", "detonat", "blast", "burst" };

	static bool LooksExplosive( GameObject go )
	{
		if ( HasWord( go.Name ) ) return true;
		foreach ( var c in go.GetComponentsInChildren<Component>() )
			if ( c.IsValid() && HasWord( c.ToString() ) ) return true;
		return false;
	}

	/// <summary>
	/// How far a bomb reaches, if it has a setting for that. They nearly all do, and it's nearly always called this.
	/// </summary>
	static float RadiusOf( GameObject go )
	{
		var most = 0f;
		foreach ( var c in go.GetComponentsInChildren<Component>() )
		{
			if ( !c.IsValid() || c is Collider || c is Rigidbody || c is Renderer ) continue;
			var settings = c.Serialize();
			if ( settings is null ) continue;
			for ( int i = 0; i < RadiusNames.Length; i++ )
			{
				var value = settings[RadiusNames[i]];
				float radius;
				if ( value is null || !float.TryParse( value.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out radius ) ) continue;
				most = MathF.Max( most, radius );
				break;
			}
		}
		return most;
	}

	static readonly string[] RadiusNames = new string[] { "ExplosionRadius", "BlastRadius", "DamageRadius", "Radius" };

	static bool HasWord( string name )
	{
		if ( name is null ) return false;
		name = name.ToLowerInvariant();
		for ( int i = 0; i < Words.Length; i++ )
			if ( name.Contains( Words[i] ) ) return true;
		return false;
	}

	void AddProbe( GameObject target, bool solid, bool explosive )
	{
		var alike = 0;
		var oldest = -1;
		for ( int i = 0; i < _probes.Count; i++ )
		{
			if ( _explosive[i] != explosive ) continue;
			alike++;
			if ( oldest < 0 ) oldest = i;
		}
		if ( alike >= (explosive ? MostExplosive : MostOthers) ) RemoveProbe( oldest );

		// (What only might fly gets one when it does. The top of the scene has all kinds of things that never do.)
		var place = Beside( target );
		_probes.Add( solid || explosive ? MakeProbe( place ) : null );
		_held.Add( place );
		_targets.Add( target );
		_places.Add( target.WorldPosition );
		_speeds.Add( Vector3.Zero );
		_moved.Add( Time.Now );
		_flight.Add( Vector3.Zero );
		_flew.Add( 0f );
		_gone.Add( 0f );
		_explosive.Add( explosive );
		_solid.Add( solid );
		_radius.Add( explosive ? RadiusOf( target ) : 0f );
		_push.Add( 0f );
		_pushed.Add( 0f );
		_hurtAt.Add( -10f );
	}

	void RemoveProbe( int i )
	{
		if ( _probes[i].IsValid() ) _probes[i].Destroy();
		_probes.RemoveAt( i ); _targets.RemoveAt( i ); _places.RemoveAt( i ); _speeds.RemoveAt( i );
		_moved.RemoveAt( i ); _flight.RemoveAt( i ); _flew.RemoveAt( i ); _gone.RemoveAt( i ); _explosive.RemoveAt( i ); _solid.RemoveAt( i );
		_push.RemoveAt( i ); _pushed.RemoveAt( i ); _hurtAt.RemoveAt( i ); _held.RemoveAt( i ); _radius.RemoveAt( i );
	}

	/// <summary>
	/// Keep the probes with what they're next to. The ones that aren't going anywhere take turns.
	/// </summary>
	void Follow()
	{
		_next++;
		for ( int i = _probes.Count - 1; i >= 0; i-- )
		{
			if ( _gone[i] > 0f )
			{
				if ( Time.Now - _gone[i] > Linger ) RemoveProbe( i );
				else if ( _explosive[i] ) FeelPush( i );
				continue;
			}
			var target = _targets[i];
			if ( !target.IsValid() ) { OnGone( i ); continue; }
			if ( _speeds[i] == Vector3.Zero && (i + _next) % 4 != 0 ) continue;
			Steady( i );
			FollowOne( i, target );
		}
		if ( _probes.Count > 0 ) LookAgain( _look++ % _probes.Count );
	}

	/// <summary>
	/// Some tools make a bomb of something that was a plain prop when it was spawned.
	/// </summary>
	void LookAgain( int i )
	{
		if ( !_explosive[i] && _targets[i].IsValid() && LooksExplosive( _targets[i] ) )
		{
			_explosive[i] = true;
			_radius[i] = RadiusOf( _targets[i] );
		}
	}

	/// <summary>
	/// A bomb is gone. Is what's left of it pushing things away?
	/// </summary>
	void FeelPush( int i )
	{
		var probe = _probes[i];
		if ( !probe.IsValid() || _pushed[i] < 0f ) return;
		if ( _pushed[i] > 0f && Time.Now - _pushed[i] > PushTime )
		{
			_pushed[i] = -1f;
			if ( Time.Now - _hurtAt[i] > PushTime * 2f ) AddBlast( _places[i], _push[i] * DamageOfPush, _radius[i] );
			return;
		}
		var body = probe.GetComponent<Rigidbody>();
		var speed = body.Velocity.Length;
		if ( speed < 25f ) return;
		if ( _pushed[i] == 0f ) _pushed[i] = Time.Now;
		_push[i] += speed;
		Hold( probe, body );
	}

	/// <summary>
	/// The wind doesn't get to take a probe with it.
	/// </summary>
	void Steady( int i )
	{
		var probe = _probes[i];
		if ( !probe.IsValid() ) return;
		var body = probe.GetComponent<Rigidbody>();
		if ( body.Velocity.Length > 1f ) Hold( probe, body );
	}

	/// <summary>
	/// Put a probe that was pushed back where it was.
	/// </summary>
	void Hold( GameObject probe, Rigidbody body )
	{
		body.Velocity = Vector3.Zero;
		body.AngularVelocity = Vector3.Zero;
		var i = _probes.IndexOf( probe );
		if ( i >= 0 ) probe.WorldPosition = _held[i];
	}

	void FollowOne( int i, GameObject target )
	{
		var place = target.WorldPosition;
		var moved = place - _places[i];
		var probe = _probes[i];
		// (A cleanup takes the probes with it)
		if ( !probe.IsValid() && moved.Length > 0.5f ) { probe = MakeProbe( place ); _probes[i] = probe; }
		if ( moved.Length < 0.5f )
		{
			// (Things only move when the physics does, which isn't every frame)
			if ( _speeds[i] == Vector3.Zero || Time.Now - _moved[i] < 0.06f ) return;
			// Something that flew and stopped is stuck in the map. Behind it is the one place that's sure to be clear.
			if ( _solid[i] && probe.IsValid() ) Place( i, probe, Beside( target ) );
			else OnFlownInto( i );
			_speeds[i] = Vector3.Zero;
			return;
		}
		_speeds[i] = moved / MathF.Max( Time.Now - _moved[i], 0.005f );
		_moved[i] = Time.Now;
		if ( _speeds[i].Length >= FlySpeed ) { _flight[i] = _speeds[i]; _flew[i] = Time.Now; }
		_places[i] = place;
		// Behind it, clear of its own shape
		Place( i, probe, place - moved.Normal * (_solid[i] ? target.GetBounds().Size.Length * 0.5f + 8f : 12f) );
	}

	void Place( int i, GameObject probe, Vector3 place )
	{
		_held[i] = place;
		probe.WorldPosition = place;
	}

	/// <summary>
	/// A place next to this, in a direction nothing looks in: bombs look straight down, and up.
	/// </summary>
	Vector3 Beside( GameObject target )
	{
		var bounds = target.GetBounds();
		var half = bounds.Size * 0.5f;
		var aside = new Vector3( half.x * 0.8f + 5f, half.y * 0.6f + 3f, half.z + 5f );
		if ( !TraceMap( bounds.Center, bounds.Center + aside ).Hit ) return bounds.Center + aside;
		aside = new Vector3( -aside.x, -aside.y, aside.z );
		return TraceMap( bounds.Center, bounds.Center + aside ).Hit ? bounds.Center : bounds.Center + aside;
	}

	/// <summary>
	/// What this was next to is gone. Its probe stays a moment.
	/// </summary>
	void OnGone( int i )
	{
		_gone[i] = Time.Now;
		_targets[i] = null;
		OnFlownInto( i );
	}

	/// <summary>
	/// If this was flying, it hit something.
	/// </summary>
	void OnFlownInto( int i )
	{
		if ( _solid[i] || _flight[i] == Vector3.Zero || Time.Now - _flew[i] > 0.25f ) return;
		var speed = _flight[i].Length;
		var way = _flight[i] / speed;
		_flight[i] = Vector3.Zero;
		var tr = TraceMap( _places[i] - way * 8f, _places[i] + way * MathF.Min( speed * MathF.Max( Time.Delta, 0.02f ) * 2.5f + 24f, 160f ) );
		if ( !tr.Hit || tr.StartedSolid ) return;
		_hitAt.Add( tr.HitPosition );
		_hitNormal.Add( tr.Normal );
		_hitTime.Add( Time.Now );
	}

	void FollowAims()
	{
		foreach ( var player in _scene.GetAllComponents<PlayerController>() )
		{
			// (Not with a tool: those pick up whatever's there)
			if ( !player.IsValid() || !HasGun( player ) ) { DropAim( player ); continue; }
			var eye = player.EyeTransform;
			var way = eye.Forward;
			var tr = TraceMap( eye.Position, eye.Position + way * 8192f );
			if ( !tr.Hit ) continue;
			// Just in front of it, or the blast that's there would be behind something for it. And not where they're looking,
			// but next to that.
			var place = tr.HitPosition + tr.Normal * 6f + eye.Right * 10f + eye.Up * 7f;
			GameObject probe;
			if ( !_aims.TryGetValue( player, out probe ) || !probe.IsValid() ) { _aims[player] = MakeProbe( place ); continue; }
			if ( (probe.WorldPosition - place).Length < 0.5f ) continue;
			probe.WorldPosition = place;
			probe.GetComponent<Rigidbody>().Velocity = Vector3.Zero;
		}
		if ( _aims.Count > 0 ) ForgetAims();
	}

	static bool HasGun( PlayerController player )
	{
		foreach ( var weapon in player.GetComponentsInChildren<BaseCombatWeapon>() )
			if ( weapon.IsValid() && weapon.Active && weapon is not ScreenWeapon ) return true;
		return false;
	}

	void DropAim( PlayerController player )
	{
		GameObject probe;
		if ( player is null || !_aims.TryGetValue( player, out probe ) ) return;
		if ( probe.IsValid() ) probe.Destroy();
		_aims.Remove( player );
	}

	/// <summary>
	/// Players who left.
	/// </summary>
	void ForgetAims()
	{
		PlayerController left = null;
		foreach ( var entry in _aims )
			if ( !entry.Key.IsValid() ) left = entry.Key;
		if ( left is null ) return;
		if ( _aims[left].IsValid() ) _aims[left].Destroy();
		_aims.Remove( left );
	}

	SceneTraceResult TraceMap( Vector3 from, Vector3 to ) => _scene.Trace.Ray( from, to ).WithTag( "world" ).WithoutTags( DestructionCompiledMap.NotSolid ).Run();

	//
	// Blasts
	//

	void FindBlasts()
	{
		if ( _hurtFrom.Count == 0 ) return;

		// One blast hurts every probe near it. Those say the same place; the ones that don't say where are the same blast
		// as a stronger one close by.
		while ( _hurtFrom.Count > 0 )
		{
			var first = 0;
			for ( int i = 1; i < _hurtFrom.Count; i++ ) if ( _hurtDamage[i] > _hurtDamage[first] ) first = i;
			var from = _hurtFrom[first];
			var damage = _hurtDamage[first];
			var reach = 0f;
			for ( int i = _hurtFrom.Count - 1; i >= 0; i-- )
			{
				var apart = (_hurtFrom[i] - from).Length;
				if ( apart > (_hurtReach[i] == 0f ? 160f : 32f) ) continue;
				reach = MathF.Max( reach, MathF.Max( _hurtReach[i], apart ) );
				_hurtFrom.RemoveAt( i ); _hurtDamage.RemoveAt( i ); _hurtReach.RemoveAt( i );
			}
			AddBlast( from, damage, reach );
		}
	}

	void AddBlast( Vector3 from, float damage, float reach )
	{
		var size = MathF.Min( MathF.Max( SizeOfDamage * MathF.Sqrt( damage ), reach * SizeOfReach ), BiggestBlast );
		if ( IsOld( from, size ) ) return;
		Remember( from, size, false );
		LastBlast = "at " + from.x.ToString( "0" ) + "," + from.y.ToString( "0" ) + "," + from.z.ToString( "0" ) + ", damage " + damage.ToString( "0" ) + ", reach " + reach.ToString( "0" ) + ", size " + size.ToString( "0" );

		// The biggest bombs go off above the ground, where a hole of this size doesn't reach it
		if ( reach > 600f || damage > 400f )
		{
			var down = TraceMap( from, from + Vector3.Down * MathF.Max( 400f, reach * 0.35f ) );
			if ( down.Hit && !down.StartedSolid && down.Distance > size ) from = down.HitPosition + Vector3.Up * 6f;
		}
		Blasts.Add( ToSurface( from, size ) );
		BlastSizes.Add( size );
	}

	/// <summary>
	/// Some games put a blast well away from what was hit, so that it's not in the way of the damage. Half-Life's are up
	/// to 60 units off the wall. The hole belongs on the wall.
	/// </summary>
	Vector3 ToSurface( Vector3 from, float size )
	{
		var nearest = size * 1.15f;
		var at = from;
		for ( int x = -1; x <= 1; x++ )
			for ( int y = -1; y <= 1; y++ )
				for ( int z = -1; z <= 1; z++ )
				{
					if ( x == 0 && y == 0 && z == 0 ) continue;
					var way = new Vector3( x, y, z ).Normal;
					var tr = TraceMap( from - way * 2f, from + way * nearest );
					if ( !tr.Hit || tr.StartedSolid ) continue;
					// Straight at it is nearest
					var straight = TraceMap( from + tr.Normal * 2f, from - tr.Normal * nearest );
					if ( straight.Hit && !straight.StartedSolid ) tr = straight;
					var far = (tr.HitPosition - from).Length;
					if ( far >= nearest ) continue;
					nearest = far;
					at = far > 6f ? tr.HitPosition + tr.Normal * 6f : from;
				}
		return at;
	}

	/// <summary>
	/// Is this a blast that's been dealt with? A shock wave does damage for seconds, from the same place. Only one that
	/// turns out much bigger than it seemed counts again.
	/// </summary>
	bool IsOld( Vector3 from, float size )
	{
		for ( int i = 0; i < _pastAt.Count; i++ )
		{
			var apart = (_pastAt[i] - from).Length;
			if ( apart > 4f && (apart > MathF.Max( 48f, _pastSize[i] * 0.6f ) || Time.Now - _pastTime[i] > 0.3f) ) continue;
			_pastTime[i] = Time.Now;
			if ( _pastExact[i] || size < _pastSize[i] * 1.35f ) return true;
			_pastSize[i] = size;
			return false;
		}
		return false;
	}

	void Remember( Vector3 from, float size, bool exact )
	{
		_pastAt.Add( from );
		_pastSize.Add( size );
		_pastTime.Add( Time.Now );
		_pastExact.Add( exact );
	}

	//
	// Shots
	//

	/// <summary>
	/// Listen to every weapon there is.
	/// </summary>
	void FindWeapons()
	{
		if ( Time.Now < _nextEars ) return;
		_nextEars = Time.Now + 0.2f;
		if ( _heard.Count > 256 ) _heard.Clear();
		foreach ( var weapon in _scene.GetAllComponents<BaseCombatWeapon>() )
		{
			if ( !weapon.IsValid() || !_heard.Add( weapon ) ) continue;
			var ear = weapon.GetComponent<DestructionEar>();
			if ( !ear.IsValid() )
			{
				ear = weapon.AddComponent<DestructionEar>();
				ear.Flags = ComponentFlags.NotSaved | ComponentFlags.NotNetworked | ComponentFlags.Hidden;
			}
			ear.Fired = _fired;
		}
	}

	/// <summary>
	/// Note what each weapon that fired was aimed at. Whether it needs a hole from here shows a moment later.
	/// </summary>
	void TakeShots()
	{
		foreach ( var weapon in _fired )
		{
			if ( !weapon.IsValid() || !IsGun( weapon ) ) continue;
			var ray = weapon.AimRay;
			_shotWeapon.Add( weapon );
			_shotFrom.Add( ray.Position );
			_shotWay.Add( ray.Forward );
			_shotTime.Add( Time.Now );
		}
		_fired.Clear();
	}

	/// <summary>
	/// Does it shoot? The physgun, the toolgun and so on have no damage tags for that reason.
	/// </summary>
	static bool IsGun( BaseCombatWeapon weapon )
	{
		if ( weapon is ScreenWeapon ) return false;
		var tags = weapon.AttackDamageTags;
		if ( tags is null ) return false;
		foreach ( var tag in tags ) return true;
		return false;
	}

	void FindShots()
	{
		for ( int i = _shotTime.Count - 1; i >= 0; i-- )
		{
			if ( Time.Now - _shotTime[i] < 0.12f ) continue;
			if ( _shotWeapon[i].IsValid() && !IsSeen( _shotFrom[i], _shotWay[i], _shotTime[i] ) ) Shoot( _shotWeapon[i], _shotFrom[i], _shotWay[i] );
			_shotWeapon.RemoveAt( i ); _shotFrom.RemoveAt( i ); _shotWay.RemoveAt( i ); _shotTime.RemoveAt( i );
		}
	}

	/// <summary>
	/// Did this shot leave a mark, or was it something that flies?
	/// </summary>
	bool IsSeen( Vector3 from, Vector3 way, float time )
	{
		for ( int i = 0; i < _lateAt.Count; i++ )
		{
			if ( MathF.Abs( _lateTime[i] - time ) > 0.13f ) continue;
			var offset = _lateAt[i] - from;
			var far = offset.Length;
			if ( far < 160f || DestructionMath.Dot( offset, way ) > far * 0.93f ) return true;
		}
		return false;
	}

	/// <summary>
	/// Work out what a weapon that leaves nothing behind has hit.
	/// </summary>
	void Shoot( BaseCombatWeapon weapon, Vector3 from, Vector3 way )
	{
		var name = weapon.ToString().ToLowerInvariant() + " " + weapon.GameObject.Name.ToLowerInvariant();
		var ballistics = weapon.Ballistics;
		var reach = ballistics.Range > 0f ? ballistics.Range : 8192f;
		if ( name.Contains( "melee" ) || name.Contains( "axe" ) || name.Contains( "crowbar" ) || name.Contains( "fist" ) || name.Contains( "knife" ) || name.Contains( "sword" ) || name.Contains( "hammer" ) ) reach = 90f;
		var pellets = Math.Clamp( ballistics.Pellets, 1, 8 );
		var spread = 0.01f;
		if ( name.Contains( "shotgun" ) ) { pellets = Math.Max( pellets, 6 ); spread = 0.06f; }

		for ( int i = 0; i < pellets; i++ )
		{
			var one = i == 0 ? way : (way + Vector3.Random * spread).Normal;
			var tr = TraceShot( weapon, from, from + one * reach );
			if ( !tr.Hit || tr.StartedSolid || !tr.GameObject.IsValid() || !tr.GameObject.Tags.Has( "world" ) ) continue;
			AddShot( tr.HitPosition, tr.Normal, tr.Surface );
		}
	}

	/// <summary>
	/// (What's in front of the map stops it.)
	/// </summary>
	SceneTraceResult TraceShot( BaseCombatWeapon weapon, Vector3 from, Vector3 to ) => _scene.Trace.Ray( from, to ).IgnoreGameObjectHierarchy( weapon.GameObject.Root ).WithoutTags( LetsShotsBy ).WithoutTags( DestructionCompiledMap.NotSolid ).Run();

	static readonly string[] LetsShotsBy = new string[] { "trigger", "playerclip", "playercontroller" };

	void AddShot( Vector3 position, Vector3 normal, Surface surface )
	{
		Shots.Add( position );
		ShotNormals.Add( normal );
		ShotMarks.Add( surface is null ? "" : surface.ResourceName );
	}

	/// <summary>
	/// What flew into the map and didn't blow up.
	/// </summary>
	void FindHits()
	{
		for ( int i = _hitTime.Count - 1; i >= 0; i-- )
		{
			if ( Time.Now - _hitTime[i] < 0.12f ) continue;
			var blew = false;
			for ( int k = 0; k < _pastAt.Count; k++ )
				if ( (_pastAt[k] - _hitAt[i]).Length < 128f && MathF.Abs( _pastTime[k] - _hitTime[i] ) < 0.3f ) blew = true;
			if ( !blew ) AddShot( _hitAt[i], _hitNormal[i], null );
			_hitAt.RemoveAt( i ); _hitNormal.RemoveAt( i ); _hitTime.RemoveAt( i );
		}
	}

	void Forget()
	{
		while ( _lateTime.Count > 0 && Time.Now - _lateTime[0] > 1f ) { _lateAt.RemoveAt( 0 ); _lateTime.RemoveAt( 0 ); }
		for ( int i = _pastTime.Count - 1; i >= 0; i-- )
		{
			if ( Time.Now - _pastTime[i] < 1.5f ) continue;
			_pastAt.RemoveAt( i ); _pastSize.RemoveAt( i ); _pastTime.RemoveAt( i ); _pastExact.RemoveAt( i );
		}
	}
}
