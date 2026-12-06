using System.Runtime.InteropServices;

namespace OnAir.Core.Webcam;

/// <summary>A camera that's currently connected. <see cref="IsActive"/> is null if it doesn't report a power state.</summary>
public sealed record CameraInfo( string Id, string Name, bool? IsActive );

/// <summary>
/// Lists cameras and detects which are streaming from their device power state. USB (UVC) cameras sit in D3
/// (low power) when idle and go to D0 (fully powered) while an app is capturing. Unlike the privacy consent
/// store, this doesn't depend on Windows recording per-app usage, which stopped working after the October 2026
/// cumulative update.
/// </summary>
/// <remarks>
/// Apps that merely enumerate or probe the camera can wake it briefly, so callers should require the
/// signal to hold for a few seconds before acting on it.
/// </remarks>
public static class CameraPowerState
{
	private const string CameraClassGuid = "{ca3e7ab9-b4c3-4ae6-8251-579ef933890f}";
	private const string UsbVideoService = "usbvideo";

	private const int CM_GETIDLIST_FILTER_SERVICE = 0x00000002;
	private const int CM_GETIDLIST_FILTER_PRESENT = 0x00000100;
	private const int CM_GETIDLIST_FILTER_CLASS = 0x00000200;
	private const int CR_SUCCESS = 0;
	private const int CR_BUFFER_SMALL = 0x1A;
	private const int PowerDeviceD0 = 1;

	private static readonly Guid DevicePropertySet = new( "a45c254e-df1c-4efd-8020-67d146a850e0" );
	private static DEVPROPKEY DeviceDescKey = new() { fmtid = DevicePropertySet, pid = 2 };
	private static DEVPROPKEY FriendlyNameKey = new() { fmtid = DevicePropertySet, pid = 14 };

	// DEVPKEY_Device_PowerData -> CM_POWER_DATA; PD_MostRecentPowerState is the DWORD at offset 4.
	private static DEVPROPKEY PowerDataKey = new() { fmtid = DevicePropertySet, pid = 32 };

	/// <summary>Connected cameras, sorted by name.</summary>
	public static IReadOnlyList<CameraInfo> ListCameras()
	{
		// Camera-class devices, plus older UVC webcams that still register under the Image class
		// (filtering by the usbvideo service avoids picking up scanners and printers).
		var ids = GetDeviceIds( CameraClassGuid, CM_GETIDLIST_FILTER_CLASS | CM_GETIDLIST_FILTER_PRESENT )
			.Union( GetDeviceIds( UsbVideoService, CM_GETIDLIST_FILTER_SERVICE | CM_GETIDLIST_FILTER_PRESENT ), StringComparer.OrdinalIgnoreCase );

		var cameras = new List<CameraInfo>();
		foreach ( var id in ids )
		{
			if ( CM_Locate_DevNodeW( out var devInst, id, 0 ) != CR_SUCCESS )
				continue;

			var name = GetString( devInst, ref FriendlyNameKey ) ?? GetString( devInst, ref DeviceDescKey ) ?? id;
			var state = GetMostRecentPowerState( devInst );
			cameras.Add( new CameraInfo( id, name, state is null ? null : state == PowerDeviceD0 ) );
		}

		return cameras.OrderBy( c => c.Name, StringComparer.CurrentCultureIgnoreCase ).ToList();
	}

	/// <summary>
	/// True if a matching camera is fully powered; false if all are idle; null if no matching camera reported
	/// a power state (not connected, or e.g. a built-in MIPI camera that doesn't idle), so the caller can rely
	/// on other signals.
	/// </summary>
	/// <param name="cameraId">Device instance ID to check, or null for any camera.</param>
	/// <param name="cameraName">Used to find the camera if its instance ID changed (e.g. plugged into another USB port).</param>
	public static bool? IsActive( string? cameraId = null, string? cameraName = null )
	{
		var cameras = ListCameras();
		if ( cameraId is not null )
		{
			var match = cameras.FirstOrDefault( c => string.Equals( c.Id, cameraId, StringComparison.OrdinalIgnoreCase ) )
				?? cameras.FirstOrDefault( c => cameraName is not null && c.Name == cameraName );
			return match?.IsActive;
		}

		if ( cameras.Any( c => c.IsActive == true ) )
			return true;
		return cameras.Any( c => c.IsActive == false ) ? false : null;
	}

	private static IEnumerable<string> GetDeviceIds( string filter, int flags )
	{
		for ( var attempt = 0; attempt < 3; attempt++ )
		{
			if ( CM_Get_Device_ID_List_SizeW( out var length, filter, flags ) != CR_SUCCESS || length <= 1 )
				return [];

			var buffer = new char[length];
			var cr = CM_Get_Device_ID_ListW( filter, buffer, length, flags );
			if ( cr == CR_BUFFER_SMALL )
				continue; // A device arrived between the two calls.
			if ( cr != CR_SUCCESS )
				return [];

			return new string( buffer ).Split( '\0', StringSplitOptions.RemoveEmptyEntries );
		}

		return [];
	}

	private static int? GetMostRecentPowerState( int devInst )
	{
		var buffer = new byte[64];
		var size = buffer.Length;
		if ( CM_Get_DevNode_PropertyW( devInst, ref PowerDataKey, out _, buffer, ref size, 0 ) != CR_SUCCESS || size < 8 )
			return null;

		return BitConverter.ToInt32( buffer, 4 );
	}

	private static string? GetString( int devInst, ref DEVPROPKEY key )
	{
		var buffer = new byte[512];
		var size = buffer.Length;
		if ( CM_Get_DevNode_PropertyW( devInst, ref key, out _, buffer, ref size, 0 ) != CR_SUCCESS || size < 2 )
			return null;

		var value = System.Text.Encoding.Unicode.GetString( buffer, 0, size ).TrimEnd( '\0' );
		return value.Length == 0 ? null : value;
	}

	[StructLayout( LayoutKind.Sequential )]
	private struct DEVPROPKEY
	{
		public Guid fmtid;
		public uint pid;
	}

	[DllImport( "cfgmgr32.dll", CharSet = CharSet.Unicode )]
	private static extern int CM_Get_Device_ID_List_SizeW( out int length, string? filter, int flags );

	[DllImport( "cfgmgr32.dll", CharSet = CharSet.Unicode )]
	private static extern int CM_Get_Device_ID_ListW( string? filter, [Out] char[] buffer, int bufferLength, int flags );

	[DllImport( "cfgmgr32.dll", CharSet = CharSet.Unicode )]
	private static extern int CM_Locate_DevNodeW( out int devInst, string deviceId, int flags );

	[DllImport( "cfgmgr32.dll" )]
	private static extern int CM_Get_DevNode_PropertyW( int devInst, ref DEVPROPKEY propertyKey, out int propertyType, [Out] byte[] buffer, ref int bufferSize, int flags );
}
