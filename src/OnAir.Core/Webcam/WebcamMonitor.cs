using System.Security;
using Microsoft.Win32;

namespace OnAir.Core.Webcam;

/// <summary>
/// One webcam check. <see cref="FromConsentStore"/> is true when Windows attributed the use to an app, so
/// the reading is reliable straight away; otherwise it's from the power state alone and should be debounced.
/// </summary>
public readonly record struct WebcamReading( bool InUse, bool FromConsentStore );

/// <summary>
/// Detects webcam use from two signals:
/// <list type="bullet">
/// <item>The Windows privacy "capability access" store: while an app is using the camera, its entry has
/// LastUsedTimeStart set and LastUsedTimeStop = 0. Precise, but Windows stopped updating it after the
/// October 2026 cumulative update (26200.9711).</item>
/// <item>The camera's device power state (see <see cref="CameraPowerState"/>): D0 while streaming, D3 when idle.
/// Works regardless, but can blip on when an app probes the camera, so callers should debounce it.</item>
/// </list>
/// </summary>
/// <remarks>
/// The consent store lives in each user's hive, so this checks every loaded user profile under HKEY_USERS.
/// That's what lets it work from a service running as LocalSystem, where HKCU is the system's hive.
/// </remarks>
public static class WebcamMonitor
{
	private const string ConsentStorePath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\webcam";

	/// <param name="cameraId">Only count this camera (device instance ID), or null for any camera.</param>
	/// <param name="cameraName">Fallback match for <paramref name="cameraId"/> if the camera moved USB ports.</param>
	public static WebcamReading Read( string? cameraId = null, string? cameraName = null )
	{
		var consent = IsInUseByConsentStore();
		var power = CameraPowerState.IsActive( cameraId, cameraName );

		if ( cameraId is null )
			return consent ? new WebcamReading( true, true ) : new WebcamReading( power == true, false );

		// The consent store doesn't say which camera an app is using, so for a specific camera the power
		// state decides. Only if that camera can't report one do we fall back to the consent store.
		return power switch
		{
			true => new WebcamReading( true, consent ),
			false => new WebcamReading( false, false ),
			null => new WebcamReading( consent, consent ),
		};
	}

	public static bool IsWebcamInUse() => Read().InUse;

	private static bool IsInUseByConsentStore()
	{
		foreach ( var sid in Registry.Users.GetSubKeyNames() )
		{
			// Real user accounts only; skip the _Classes hives and the built-in service accounts.
			if ( !sid.StartsWith( "S-1-5-21-", StringComparison.Ordinal ) || sid.EndsWith( "_Classes", StringComparison.Ordinal ) )
				continue;

			try
			{
				using var store = Registry.Users.OpenSubKey( $@"{sid}\{ConsentStorePath}" );
				if ( store is not null && IsAnyAppActive( store ) )
					return true;
			}
			catch ( Exception ex ) when ( ex is SecurityException or UnauthorizedAccessException or IOException )
			{
				// Hive unloading or not readable by this account (e.g. running unelevated for debugging).
			}
		}

		return false;
	}

	private static bool IsAnyAppActive( RegistryKey store )
	{
		// Packaged (Store) apps are direct children; classic desktop apps are under NonPackaged.
		if ( AnyChildActive( store ) )
			return true;

		using var nonPackaged = store.OpenSubKey( "NonPackaged" );
		return nonPackaged is not null && AnyChildActive( nonPackaged );
	}

	private static bool AnyChildActive( RegistryKey parent )
	{
		foreach ( var name in parent.GetSubKeyNames() )
		{
			using var app = parent.OpenSubKey( name );
			if ( app?.GetValue( "LastUsedTimeStop" ) is long stop && stop == 0
				&& app.GetValue( "LastUsedTimeStart" ) is long start && start > 0 )
			{
				return true;
			}
		}

		return false;
	}
}
