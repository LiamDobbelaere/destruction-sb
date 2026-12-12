using Sandbox.UI;

//
// The World Destruction page in Sandbox's spawn menu (utility tab, World group), for admins: turn destruction on
// or off for this map, and repair the map. It starts off on every map.
//
// Sandbox's settings pages are a sheet of [Property] rows, but a script can't choose which properties a sheet
// shows, so the rows are built by hand from the sheet's own classes, to look the same.
//

[Icon( "whatshot" ), Title( "World Destruction" ), Group( "#spawnmenu.utility.group.world" ), Order( 50 )]
public sealed class DestructionSettingsPage : UtilityPage
{
	public DestructionSettingsPage()
	{
		AddClass( "page" );

		var sheet = AddChild<UISheet>();
		var group = sheet.AddChild<Panel>( "sheet-group" );
		var header = group.AddChild<Panel>( "header" );
		header.AddChild<Label>( "title" ).Text = "World Destruction";
		var rows = group.AddChild<Panel>( "rows" );

		System.Action<bool> changed = on => WorldDestruction.SetEnabled( on );
		AddSwitch( rows, "Destructible World",
			"Explosions, bullets, car crashes and the Destruction tool damage the map. Off when a map loads.",
			WorldDestruction.IsEnabled(), changed );

		System.Action repair = () => WorldDestruction.RequestRepair();
		AddButton( rows, "Repair the Map", "Puts back everything that's been blown away. A map cleanup does this too.", "Repair", repair );
	}

	/// <summary>
	/// Only admins can change it.
	/// </summary>
	public override bool IsPageVisible() => Permissions.Has( Connection.Local, Permissions.Admin );

	/// <summary>
	/// A row with its name on the left and an on/off switch on the right, like the sheet makes for a bool.
	/// </summary>
	static void AddSwitch( Panel rows, string name, string hint, bool value, System.Action<bool> changed )
	{
		var row = rows.AddChild<Panel>( "sheet-row toggle" );
		var label = new UIHintLabel();
		label.Hint = hint;
		label.Text = name;
		label.AddClass( "label" );
		row.AddChild( label );

		var control = row.AddChild<Panel>( "control" );
		var toggle = new SwitchControl();
		toggle.Value = value;
		toggle.OnValueChanged = changed;
		control.AddChild( toggle );

		// Setting the value doesn't count as a toggle, so pass it on too
		System.Action flip = () =>
		{
			toggle.Value = !toggle.Value;
			changed( toggle.Value );
		};
		label.AddEventListener( "onclick", flip );
	}

	/// <summary>
	/// A row with its name on the left and a button on the right.
	/// </summary>
	static void AddButton( Panel rows, string name, string hint, string text, System.Action pressed )
	{
		var row = rows.AddChild<Panel>( "sheet-row" );
		var label = new UIHintLabel();
		label.Hint = hint;
		label.Text = name;
		label.AddClass( "label" );
		row.AddChild( label );

		var control = row.AddChild<Panel>( "control" );
		control.AddChild( new Button( text, "build", pressed ) );
	}
}
