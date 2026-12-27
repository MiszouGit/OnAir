using System.Text.Json.Serialization;
using OnAir.Core.Tuya;

namespace OnAir.Core.Settings;

public static class OnAirService
{
	/// <summary>Windows service name, also used as the Event Log source.</summary>
	public const string Name = "OnAir";
}

/// <summary>Written by the config app, read by the service.</summary>
public sealed class OnAirSettings
{
	public string Region { get; set; } = "us";
	public string? Email { get; set; }

	/// <summary>DPAPI (machine scope) encrypted password; see <see cref="PasswordProtector"/>.</summary>
	public string? ProtectedPassword { get; set; }

	/// <summary>Last token the config app obtained, so the service doesn't have to sign in again straight away.</summary>
	[JsonIgnore]
	public TuyaToken? Token
	{
		get => TokenProtector.Unprotect( ProtectedToken );
		set => ProtectedToken = value is null ? null : TokenProtector.Protect( value );
	}

	/// <summary>How <see cref="Token"/> is saved: DPAPI (machine scope) encrypted, like the password.</summary>
	public string? ProtectedToken { get; set; }

	/// <summary>Devices to switch on while the webcam is in use.</summary>
	public List<SelectedDevice> Devices { get; set; } = [];

	/// <summary>Only react to this camera (device instance ID); null means any camera.</summary>
	public string? CameraId { get; set; }

	/// <summary>The selected camera's name, for display and to find it again if its instance ID changes.</summary>
	public string? CameraName { get; set; }

	public bool HasAccount => !string.IsNullOrEmpty( Email ) && !string.IsNullOrEmpty( ProtectedPassword );
}

public sealed record SelectedDevice( string Id, string Name );

/// <summary>The account's device list as last fetched by the config app, so it doesn't have to ask Tuya every time it opens.</summary>
public sealed record DeviceCache( string Region, string Email, DateTimeOffset FetchedAt, IReadOnlyList<TuyaDevice> Devices )
{
	/// <summary>
	/// Tuya rate limits device discovery ("FrequentlyInvoke"). The limit isn't documented; Home Assistant's
	/// integration settled on roughly 10 minutes between discoveries, so we do the same.
	/// </summary>
	public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes( 10 );

	public DateTimeOffset NextRefreshAt => FetchedAt + RefreshInterval;

	public bool IsFor( string region, string email ) =>
		Region == region && string.Equals( Email, email, StringComparison.OrdinalIgnoreCase );
}

/// <summary>Written by the service so the config app can show what it's doing.</summary>
public sealed record ServiceStatus( DateTimeOffset UpdatedAt, bool WebcamInUse, string? Error, IReadOnlyList<DeviceStatus> Devices );

public sealed record DeviceStatus( string Id, string Name, bool? IsOn, string? Error );
