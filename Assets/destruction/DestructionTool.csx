//
// A toolgun mode for blowing holes in the map. The work is done by WorldDestruction (WorldDestruction.csx),
// which also reacts to every explosion in the game - grenades, rockets and dynamite make holes on their own.
// Nothing happens while world destruction is off, which it is when a map loads.
//

/// <summary>
/// Blows holes in the map where you aim.
/// </summary>
[Title( "Destruction" )]
[Icon( "💥" )]
[ClassName( "destructiontool" )]
[Group( "#tool.group.tools" )]
public sealed class DestructionTool : ToolMode
{
	/// <summary>
	/// How big a hole to blow, in units. A grenade makes a 64 unit one.
	/// </summary>
	[Property, Range( 8f, 128f ), Step( 4f ), Title( "Radius" )]
	public float Radius { get; set; } = 48f;

	public override string Description => WorldDestruction.IsEnabled()
		? "Blow holes in the map. Explosions do this too."
		: "World destruction is off on this map. An admin can turn it on in the spawn menu: World > World Destruction.";

	protected override void OnStart()
	{
		base.OnStart();

		RegisterAction( ToolInput.Primary, () => "Blow a hole", OnBlast );
		RegisterAction( ToolInput.Secondary, () => "Set off an explosion", OnExplode );
	}

	void OnBlast()
	{
		var select = TraceSelect();
		if ( !select.IsValid() ) return;

		Blast( select.WorldPosition(), Radius );
		ShootEffects( select );
	}

	void OnExplode()
	{
		var select = TraceSelect();
		if ( !select.IsValid() ) return;

		Explode( select.WorldPosition(), Radius );
		ShootEffects( select );
	}

	/// <summary>
	/// Just the hole, no damage or effects.
	/// </summary>
	[Rpc.Host( NetFlags.OwnerOnly )]
	public void Blast( Vector3 position, float radius )
	{
		if ( !FireToolAction( ToolInput.Primary ) ) return;

		WorldDestruction.RequestBlast( position, radius );

		FirePostToolAction( ToolInput.Primary );
	}

	/// <summary>
	/// A real explosion, the same one weapons make. It hurts and pushes things, and the hole comes from
	/// WorldDestruction hearing about it.
	/// </summary>
	[Rpc.Host( NetFlags.OwnerOnly )]
	public void Explode( Vector3 position, float radius )
	{
		if ( !FireToolAction( ToolInput.Secondary ) ) return;

		Explosion.Spawn( new ExplosionEvent
		{
			Source = GameObject,
			Attacker = Player?.GameObject,
			Position = position,
			Rotation = Rotation.Identity,
			Radius = radius / WorldDestruction.ExplosionRadiusScale,
			Damage = 50f,
			ForceScale = 1f
		} );

		FirePostToolAction( ToolInput.Secondary );
	}
}
