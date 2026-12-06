using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OnAir.Core.Settings;

/// <summary>
/// Settings and status files in %ProgramData%\OnAir, shared between the config app (the signed-in user)
/// and the service (LocalSystem).
/// </summary>
public static class SettingsStore
{
	public static string DataDirectory { get; } =
		Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.CommonApplicationData ), "OnAir" );

	public static string SettingsPath { get; } = Path.Combine( DataDirectory, "settings.json" );
	public static string StatusPath { get; } = Path.Combine( DataDirectory, "status.json" );
	public static string DeviceCachePath { get; } = Path.Combine( DataDirectory, "devices.json" );

	private static readonly JsonSerializerOptions Json = new( JsonSerializerDefaults.Web ) { WriteIndented = true };

	public static OnAirSettings Load() => Read<OnAirSettings>( SettingsPath ) ?? new OnAirSettings();

	public static void Save( OnAirSettings settings ) => WriteAtomic( SettingsPath, settings );

	public static ServiceStatus? LoadStatus()
	{
		try
		{
			return Read<ServiceStatus>( StatusPath );
		}
		catch ( Exception ex ) when ( ex is IOException or UnauthorizedAccessException or JsonException )
		{
			return null;
		}
	}

	public static void SaveStatus( ServiceStatus status ) => WriteAtomic( StatusPath, status );

	public static DeviceCache? LoadDeviceCache()
	{
		try
		{
			return Read<DeviceCache>( DeviceCachePath );
		}
		catch ( Exception ex ) when ( ex is IOException or UnauthorizedAccessException or JsonException )
		{
			return null;
		}
	}

	public static void SaveDeviceCache( DeviceCache cache ) => WriteAtomic( DeviceCachePath, cache );

	public static string Serialize<T>( T value ) => JsonSerializer.Serialize( value, Json );

	private static T? Read<T>( string path ) where T : class
	{
		for ( var attempt = 1; ; attempt++ )
		{
			try
			{
				if ( !File.Exists( path ) )
					return null;

				// Allow the other process to replace the file while we have it open.
				using var stream = new FileStream( path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete );
				return JsonSerializer.Deserialize<T>( stream, Json );
			}
			catch ( IOException ) when ( attempt < 3 )
			{
				Thread.Sleep( 50 );
			}
		}
	}

	private static void WriteAtomic<T>( string path, T value )
	{
		Directory.CreateDirectory( DataDirectory );
		var temp = path + ".tmp";
		File.WriteAllText( temp, Serialize( value ) );
		File.Move( temp, path, overwrite: true );
	}
}

/// <summary>
/// Encrypts the SmartLife password with DPAPI in machine scope, so the service (LocalSystem) can decrypt
/// what the config app (the user) saved. Anything running on this PC can decrypt it, but it isn't
/// readable from a copied file on another machine.
/// </summary>
public static class PasswordProtector
{
	private static readonly byte[] Entropy = "OnAir.SmartLife.v1"u8.ToArray();

	public static string Protect( string password ) =>
		Convert.ToBase64String( ProtectedData.Protect( Encoding.UTF8.GetBytes( password ), Entropy, DataProtectionScope.LocalMachine ) );

	public static string Unprotect( string protectedPassword ) =>
		Encoding.UTF8.GetString( ProtectedData.Unprotect( Convert.FromBase64String( protectedPassword ), Entropy, DataProtectionScope.LocalMachine ) );
}
