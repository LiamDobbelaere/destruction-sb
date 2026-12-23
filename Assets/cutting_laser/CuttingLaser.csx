using Sandbox.UI;

//
// A weapon that cuts straight through the map: walls, floors, whatever its beam goes through. Cut all the way around
// something and it falls. The cutting is done by WorldDestruction (see "Laser cuts" there), so it does nothing while
// world destruction is off, which it is when a map loads.
//
// Whoever holds it works out where the beam sweeps, and asks the host to cut that. Everyone draws the beam for
// themselves, from where the holder is looking.
//

/// <summary>
/// Cuts through the map with a beam as long as you want it.
/// </summary>
[Title( "Cutting Laser" ), Icon( "flare" )]
public sealed class CuttingLaser : ScreenWeapon
{
	public const float MinLength = 32f;
	public const float MaxLength = 1024f;

	/// <summary>
	/// How far the beam reaches, in units.
	/// </summary>
	[Property, Sync, Range( 32f, 1024f ), Step( 8f )]
	public float Length { get; set; } = 256f;

	/// <summary>
	/// Is the beam on?
	/// </summary>
	[Sync] public bool IsCutting { get; set; }

	[Property] public LineRenderer Beam { get; set; }

	/// <summary>
	/// What shows where the beam goes into something.
	/// </summary>
	[Property] public GameObject ImpactEffect { get; set; }

	/// <summary>The beam sends a cut this often, in seconds, if it's moved.</summary>
	const float CutDelay = 0.07f;
	/// <summary>The furthest it turns in one cut, in degrees: a quick swing is cut in several.</summary>
	const float MostTurn = 12f;
	/// <summary>The most cuts for one swing.</summary>
	const int MostSteps = 4;

	public CuttingLaser()
	{
		UsesAmmo = false;
		AttackDamageTags = [];
	}

	public override bool IsInUse() => IsCutting;

	// The beam as it was last cut: where it started and which way it went
	Vector3 _cutFrom;
	Vector3 _cutWay;
	float _cutLength;
	RealTimeSince _sinceCut;
	RealTimeSince _sinceAdjusted = 10f;
	bool _aiming;

	protected override void OnControl()
	{
		var player = Owner;
		if ( !player.IsValid() ) return;

		var cutting = Input.Down( "attack1" );
		_aiming = Input.Down( "attack2" );

		// The wheel only changes the length while a button's down, so it still picks weapons otherwise
		if ( (cutting || _aiming) && !Input.MouseWheel.IsNearZeroLength )
		{
			var step = MathF.Max( 8f, (Length * 0.125f).SnapToGrid( 8f ) );
			Length = (Length + Input.MouseWheel.y * step).SnapToGrid( 8f ).Clamp( MinLength, MaxLength );
			_sinceAdjusted = 0;
			Sandbox.Inventory.ConsumeMouseWheel();
		}

		Sweep( player.EyeTransform, cutting );

		UpdateLabel();
		ApplyCoilSpin();
	}

	void Sweep( Transform eye, bool cutting )
	{
		var from = eye.Position;
		var way = eye.Forward;

		if ( cutting && !IsCutting )
		{
			// Straight in: as wide as it's thick
			var side = eye.Right * (WorldDestruction.LaserWidth * 0.5f);
			Cut( from - side, way, from + side, way, Length );
			SpinCoil();
			Remember( from, way );
		}
		else if ( IsCutting && (_sinceCut > CutDelay || !cutting) && (cutting || _sinceCut > 0f) )
		{
			var moved = (from + way * Length).Distance( _cutFrom + _cutWay * Length );
			if ( moved > 1f || _cutLength != Length )
			{
				var turn = Vector3.GetAngle( _cutWay, way );
				var steps = Math.Clamp( (int)MathF.Ceiling( turn / MostTurn ), 1, MostSteps );
				for ( int i = 0; i < steps; i++ )
				{
					var a = i / (float)steps;
					var b = (i + 1) / (float)steps;
					Cut( Vector3.Lerp( _cutFrom, from, a ), Vector3.Slerp( _cutWay, way, a ).Normal, Vector3.Lerp( _cutFrom, from, b ), Vector3.Slerp( _cutWay, way, b ).Normal, Length );
				}
				SpinCoil();
				Remember( from, way );
			}
		}
		IsCutting = cutting;
	}

	void Remember( Vector3 from, Vector3 way )
	{
		_cutFrom = from;
		_cutWay = way;
		_cutLength = Length;
		_sinceCut = 0;
	}

	/// <summary>
	/// Cut everything between where the beam was and where it is now.
	/// </summary>
	[Rpc.Host( NetFlags.OwnerOnly )]
	void Cut( Vector3 fromA, Vector3 wayA, Vector3 fromB, Vector3 wayB, float length )
	{
		var player = Owner;
		if ( !player.IsValid() ) return;

		// Only from where they are
		var eye = player.EyeTransform.Position;
		if ( fromA.Distance( eye ) > 256f || fromB.Distance( eye ) > 256f ) return;

		length = length.Clamp( MinLength, MaxLength );
		WorldDestruction.RequestLaser( fromA, fromA + wayA.Normal * length, fromB, fromB + wayB.Normal * length );
	}

	//
	// The beam. It comes out of the gun, but cuts where the crosshair is: so it runs to where it goes in, and on from
	// there along the line of sight.
	//

	GameObject _impact;

	protected override void OnPreRender()
	{
		if ( !Beam.IsValid() ) return;

		var player = Owner;
		var held = player.IsValid();
		if ( !held || (!IsCutting && !(_aiming && !IsProxy)) )
		{
			HideBeam();
			return;
		}

		var eye = player.EyeTransform;
		var from = GetMuzzleTransform().Position;
		var end = eye.Position + eye.Forward * Length;
		var tr = Scene.Trace.Ray( eye.Position, end ).WithTag( "world" ).Run();
		var entry = tr.Hit ? tr.HitPosition : eye.Position + eye.Forward * Length * 0.5f;

		var points = new List<Vector3>();
		points.Add( from );
		points.Add( entry );
		points.Add( end );
		Beam.VectorPoints = points;
		// Thin when it's only showing how far it reaches
		Beam.Width = IsCutting ? 0.8f + MathF.Sin( Time.Now * 60f ) * 0.15f : 0.2f;
		if ( !Beam.GameObject.Enabled ) Beam.GameObject.Enabled = true;

		if ( !IsCutting || !tr.Hit || !ImpactEffect.IsValid() )
		{
			RemoveImpact();
			return;
		}
		var at = new Transform( entry, Rotation.LookAt( tr.Normal ) );
		if ( !_impact.IsValid() )
		{
			_impact = ImpactEffect.Clone( at );
			_impact.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
			PhysgunEffectColor.Apply( _impact, BeamColor );
		}
		_impact.WorldTransform = at;
	}

	static readonly Color BeamColor = new Color( 1f, 0.12f, 0.05f );

	void HideBeam()
	{
		if ( Beam.IsValid() && Beam.GameObject.Enabled ) Beam.GameObject.Enabled = false;
		RemoveImpact();
	}

	void RemoveImpact()
	{
		if ( _impact.IsValid() ) _impact.Destroy();
		_impact = null;
	}

	protected override void OnDisabled()
	{
		if ( !IsProxy ) IsCutting = false;
		_aiming = false;
		HideBeam();
		RemoveLabel();
		base.OnDisabled();
	}

	//
	// How long the beam is, under the crosshair. (Scripts can't draw on the HUD or the gun's screen themselves, but they
	// can put a label on it.)
	//

	Label _label;

	void UpdateLabel()
	{
		var text = !WorldDestruction.IsEnabled() ? "World destruction is off. An admin can turn it on in the spawn menu: World > World Destruction"
			: _aiming || IsCutting || _sinceAdjusted < 1.5f ? $"{Length:0} units"
			: "";
		if ( text == "" )
		{
			RemoveLabel();
			return;
		}

		if ( _label is null || !_label.IsValid() )
		{
			var hud = Scene.GetAllComponents<ScreenPanel>().FirstOrDefault()?.GetPanel();
			if ( hud is null ) return;
			_label = new Label();
			_label.Style.Position = PositionMode.Absolute;
			_label.Style.Left = Sandbox.UI.Length.Percent( 0f );
			_label.Style.Width = Sandbox.UI.Length.Percent( 100f );
			_label.Style.Top = Sandbox.UI.Length.Percent( 60f );
			_label.Style.TextAlign = TextAlign.Center;
			_label.Style.FontSize = 24f;
			_label.Style.FontColor = Color.White;
			hud.AddChild( _label );
		}
		_label.Text = text;
	}

	void RemoveLabel()
	{
		_label?.Delete( true );
		_label = null;
	}
}
