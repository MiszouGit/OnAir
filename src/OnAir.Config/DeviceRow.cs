using System.ComponentModel;
using OnAir.Core.Tuya;

namespace OnAir.Config;

public sealed class DeviceRow( string id, string name ) : INotifyPropertyChanged
{
	private bool isSelected;

	public string Id { get; } = id;
	public string Name { get; private set; } = name;
	public string Type { get; private set; } = "";
	public string Status { get; private set; } = "Not loaded";
	public bool CanSelect { get; private set; } = true;

	public bool IsSelected
	{
		get => isSelected;
		set
		{
			if ( isSelected == value )
				return;
			isSelected = value;
			OnPropertyChanged( nameof( IsSelected ) );
		}
	}

	public event PropertyChangedEventHandler? PropertyChanged;

	public void Update( TuyaDevice device )
	{
		Name = device.Name;
		Type = device.Type;
		CanSelect = device.SupportsOnOff || IsSelected;
		Status = !device.SupportsOnOff ? "Not supported"
			: device.Online == false ? "Offline"
			: device.IsOn switch { true => "On", false => "Off", null => "Online" };
		OnPropertyChanged( "" );
	}

	public void MarkMissing()
	{
		Status = "Not in account";
		OnPropertyChanged( nameof( Status ) );
	}

	private void OnPropertyChanged( string name ) => PropertyChanged?.Invoke( this, new PropertyChangedEventArgs( name ) );
}
