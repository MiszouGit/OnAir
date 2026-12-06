using System.Collections.ObjectModel;
using System.IO;
using System.ComponentModel;
using System.Net.Http;
using System.ServiceProcess;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using OnAir.Core.Settings;
using OnAir.Core.Tuya;
using OnAir.Core.Webcam;

namespace OnAir.Config;

public partial class MainWindow : Window
{
	private static readonly TimeSpan TestDuration = TimeSpan.FromSeconds( 5 );

	private readonly TuyaClient client = new( new HttpClient { Timeout = TimeSpan.FromSeconds( 20 ) } );
	private readonly ObservableCollection<DeviceRow> rows = [];
	private readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromSeconds( 2 ) };

	private OnAirSettings settings = new();
	private TuyaSession? session;
	private DeviceCache? deviceCache;
	private DateTimeOffset nextRefreshAt;
	private bool busy;
	private string? cameraListKey;
	private bool updatingCameras;

	public MainWindow()
	{
		InitializeComponent();

		RegionBox.ItemsSource = TuyaRegion.All;
		DeviceList.ItemsSource = rows;

		try
		{
			settings = SettingsStore.Load();
		}
		catch ( Exception ex )
		{
			SaveStatusText.Text = $"Couldn't read {SettingsStore.SettingsPath}: {ex.Message}";
		}

		RegionBox.SelectedItem = TuyaRegion.All.FirstOrDefault( r => r.Code == settings.Region ) ?? TuyaRegion.All[0];
		EmailBox.Text = settings.Email ?? "";

		// Show the saved selection straight away; Refresh fills in names and status from the account.
		foreach ( var d in settings.Devices )
			AddRow( new DeviceRow( d.Id, d.Name ) { IsSelected = true } );

		if ( settings.HasAccount )
		{
			try
			{
				var password = PasswordProtector.Unprotect( settings.ProtectedPassword! );
				AttachSession( new TuyaSession( client, settings.Region, settings.Email!, password, settings.Token ) );
			}
			catch ( Exception )
			{
				AccountStatusText.Text = "Saved password couldn't be decrypted. Please sign in again.";
			}
		}

		LoadCachedDevices();
		UpdateAccountUi();
		UpdateCameras();
		UpdateServiceStatus();
		UpdateRefreshUi();
		statusTimer.Tick += ( _, _ ) =>
		{
			UpdateCameras();
			UpdateServiceStatus();
			UpdateRefreshUi();
		};
		statusTimer.Start();

		Loaded += async ( _, _ ) =>
		{
			// Only ask Tuya on startup if there's no cached list for this account yet.
			if ( session is not null && deviceCache is null )
				await RefreshDevicesAsync();
			else if ( session is null )
				EmailBox.Focus();
		};
	}

	/// <summary>Shows the cached device list if it belongs to the saved account.</summary>
	private void LoadCachedDevices()
	{
		var cache = SettingsStore.LoadDeviceCache();
		if ( cache is null || settings.Email is null || !cache.IsFor( settings.Region, settings.Email ) )
			return;

		deviceCache = cache;
		nextRefreshAt = cache.NextRefreshAt;
		ShowDevices( cache.Devices );
	}

	private async void SignIn_Click( object sender, RoutedEventArgs e )
	{
		var region = ( RegionBox.SelectedItem as TuyaRegion )?.Code ?? "us";
		var email = EmailBox.Text.Trim();
		var password = PasswordBox.Password;
		if ( email.Length == 0 || password.Length == 0 )
		{
			AccountStatusText.Text = "Enter your SmartLife email and password.";
			return;
		}

		var candidate = new TuyaSession( client, region, email, password );
		using ( Busy( AccountStatusText, "Signing in…" ) )
		{
			try
			{
				await candidate.SignInAsync();
			}
			catch ( Exception ex ) when ( ex is TuyaException or HttpRequestException or TaskCanceledException )
			{
				AccountStatusText.Text = $"Sign-in failed: {ex.Message}";
				return;
			}
		}

		settings.Region = region;
		settings.Email = email;
		settings.ProtectedPassword = PasswordProtector.Protect( password );
		settings.Token = candidate.Token;
		PasswordBox.Clear();
		AttachSession( candidate );
		SaveSettings( "Signed in and saved" );
		UpdateAccountUi();

		// Signing in again to the same account keeps the cached list; a different account starts fresh.
		if ( deviceCache is not null && !deviceCache.IsFor( region, email ) )
		{
			deviceCache = null;
			nextRefreshAt = DateTimeOffset.MinValue;
		}

		if ( deviceCache is null || DateTimeOffset.UtcNow >= nextRefreshAt )
			await RefreshDevicesAsync();
		else
			UpdateRefreshUi();
	}

	private void SignOut_Click( object sender, RoutedEventArgs e )
	{
		var answer = MessageBox.Show( this,
			"Remove the saved SmartLife password? The service won't be able to switch devices until you sign in again.",
			"Sign out", MessageBoxButton.OKCancel, MessageBoxImage.Question );
		if ( answer != MessageBoxResult.OK )
			return;

		settings.ProtectedPassword = null;
		settings.Token = null;
		session = null;
		SaveSettings( "Signed out" );
		UpdateAccountUi();
		UpdateRefreshUi();
	}

	private async void Refresh_Click( object sender, RoutedEventArgs e ) => await RefreshDevicesAsync();

	private async Task RefreshDevicesAsync()
	{
		if ( session is null )
		{
			DeviceStatusText.Text = "Sign in to load your devices.";
			return;
		}

		if ( DateTimeOffset.UtcNow < nextRefreshAt )
		{
			UpdateRefreshUi();
			return;
		}

		IReadOnlyList<TuyaDevice> devices;
		using ( Busy( DeviceStatusText, "Loading devices…" ) )
		{
			try
			{
				devices = await session.GetDevicesAsync();
			}
			catch ( TuyaException ex ) when ( ex.Code == TuyaException.FrequentlyInvoke )
			{
				// Tuya says we asked too soon (e.g. another app refreshed recently); wait a full interval from now.
				nextRefreshAt = DateTimeOffset.UtcNow + DeviceCache.RefreshInterval;
				DeviceStatusText.Text = "SmartLife says the device list was requested too recently.";
				return;
			}
			catch ( Exception ex ) when ( ex is TuyaException or HttpRequestException or TaskCanceledException )
			{
				DeviceStatusText.Text = $"Couldn't load devices: {ex.Message}";
				return;
			}
		}

		deviceCache = new DeviceCache( session.Region, session.Email, DateTimeOffset.UtcNow, devices );
		nextRefreshAt = deviceCache.NextRefreshAt;
		try
		{
			SettingsStore.SaveDeviceCache( deviceCache );
		}
		catch ( Exception ex ) when ( ex is IOException or UnauthorizedAccessException )
		{
			DeviceStatusText.Text = $"Couldn't cache the device list: {ex.Message}";
		}

		ShowDevices( devices );
		UpdateRefreshUi();
	}

	private void ShowDevices( IReadOnlyList<TuyaDevice> devices )
	{
		// Merge: account devices in name order (controllable ones first), then saved selections that weren't found.
		var existing = rows.ToDictionary( r => r.Id );
		var ordered = new List<DeviceRow>();
		foreach ( var device in devices.OrderBy( d => !d.SupportsOnOff ).ThenBy( d => d.Name, StringComparer.CurrentCultureIgnoreCase ) )
		{
			if ( !existing.Remove( device.Id, out var row ) )
				row = new DeviceRow( device.Id, device.Name );
			row.Update( device );
			ordered.Add( row );
		}

		foreach ( var missing in existing.Values )
		{
			missing.MarkMissing();
			ordered.Add( missing );
		}

		foreach ( var row in rows )
			row.PropertyChanged -= Row_PropertyChanged;
		rows.Clear();
		foreach ( var row in ordered )
			AddRow( row );
	}

	/// <summary>Enables Refresh only once the rate-limit interval has passed, and says when that will be.</summary>
	private void UpdateRefreshUi()
	{
		var now = DateTimeOffset.UtcNow;
		var waiting = now < nextRefreshAt;
		RefreshButton.IsEnabled = !busy && session is not null && !waiting;

		var interval = $"SmartLife only allows the device list to be refreshed every {DeviceCache.RefreshInterval.TotalMinutes:0} minutes.";
		RefreshButton.ToolTip = session is null ? "Sign in to load your devices."
			: waiting ? $"{interval} Available at {FormatTime( nextRefreshAt )}."
			: "Fetch the latest device list from SmartLife.";

		if ( deviceCache is null )
		{
			DeviceCacheText.Text = waiting ? $"{interval} You can try again at {FormatTime( nextRefreshAt )}." : "";
			return;
		}

		var switchable = deviceCache.Devices.Count( d => d.SupportsOnOff );
		var summary = $"{switchable} switchable device(s). List and status as of {FormatTime( deviceCache.FetchedAt )}.";
		DeviceCacheText.Text = waiting
			? $"{summary} {interval} Next refresh available at {FormatTime( nextRefreshAt )}."
			: $"{summary} Refresh to get the latest.";
	}

	private static string FormatTime( DateTimeOffset time )
	{
		var local = time.ToLocalTime();
		return local.Date == DateTime.Today ? local.ToString( "t" ) : local.ToString( "g" );
	}

	private async void Test_Click( object sender, RoutedEventArgs e )
	{
		var selected = rows.Where( r => r.IsSelected ).ToList();
		if ( session is null || selected.Count == 0 )
		{
			DeviceStatusText.Text = session is null ? "Sign in first." : "Tick at least one device to test.";
			return;
		}

		using ( Busy( DeviceStatusText, "Testing…" ) )
		{
			try
			{
				await Task.WhenAll( selected.Select( r => session.SetPowerAsync( r.Id, true ) ) );
				await Task.Delay( TestDuration );

				// Leave them on if the webcam is in use right now, so we don't fight the service.
				var keepOn = SettingsStore.LoadStatus()?.WebcamInUse == true;
				await Task.WhenAll( selected.Select( r => session.SetPowerAsync( r.Id, keepOn ) ) );
			}
			catch ( Exception ex ) when ( ex is TuyaException or HttpRequestException or TaskCanceledException )
			{
				DeviceStatusText.Text = $"Test failed: {ex.Message}";
				return;
			}
		}

		DeviceStatusText.Text = "Test complete.";
	}

	private void Close_Click( object sender, RoutedEventArgs e ) => Close();

	private void AddRow( DeviceRow row )
	{
		row.PropertyChanged += Row_PropertyChanged;
		rows.Add( row );
	}

	private void Row_PropertyChanged( object? sender, PropertyChangedEventArgs e )
	{
		if ( e.PropertyName != nameof( DeviceRow.IsSelected ) )
			return;

		settings.Devices = rows.Where( r => r.IsSelected ).Select( r => new SelectedDevice( r.Id, r.Name ) ).ToList();
		SaveSettings( "Saved" );
	}

	private void AttachSession( TuyaSession newSession )
	{
		session = newSession;

		// Persist refreshed tokens so the service can reuse them instead of signing in again.
		newSession.TokenChanged += token => Dispatcher.Invoke( () =>
		{
			if ( session != newSession )
				return;
			settings.Token = token;
			SaveSettings( null );
		} );
	}

	/// <summary>
	/// Keeps the camera picker in step with what's plugged in (it's only shown when there's more than one
	/// camera, or one was chosen before), and shows each camera's live state so users can tell them apart.
	/// </summary>
	private void UpdateCameras()
	{
		var cameras = CameraPowerState.ListCameras();

		// Only rebuild the list when cameras come or go (or the selection changes), so an open dropdown isn't disturbed.
		var key = string.Join( "|", cameras.Select( c => c.Id ) ) + "#" + settings.CameraId;
		if ( key != cameraListKey )
		{
			cameraListKey = key;

			var options = new List<CameraOption> { new( null, null, "Any camera" ) };
			options.AddRange( cameras.Select( c => new CameraOption( c.Id, c.Name, c.Name ) ) );

			var selected = options.FirstOrDefault( o => o.Id is not null && string.Equals( o.Id, settings.CameraId, StringComparison.OrdinalIgnoreCase ) )
				?? options.FirstOrDefault( o => o.Id is not null && settings.CameraName is not null && o.Name == settings.CameraName );
			if ( settings.CameraId is not null && selected is null )
			{
				// Keep the saved choice visible (and selected) while that camera is unplugged.
				selected = new CameraOption( settings.CameraId, settings.CameraName, $"{settings.CameraName ?? "Saved camera"} (not connected)" );
				options.Add( selected );
			}

			updatingCameras = true;
			CameraBox.ItemsSource = options;
			CameraBox.SelectedItem = selected ?? options[0];
			updatingCameras = false;

			CameraGroup.Visibility = cameras.Count > 1 || settings.CameraId is not null ? Visibility.Visible : Visibility.Collapsed;
		}

		CameraStateText.Text = cameras.Count == 0
			? "No cameras found."
			: string.Join( Environment.NewLine, cameras.Select( c => $"{c.Name}: " + c.IsActive switch
			{
				true => "in use",
				false => "idle",
				null => "state unknown",
			} ) );
	}

	private void CameraBox_SelectionChanged( object sender, System.Windows.Controls.SelectionChangedEventArgs e )
	{
		if ( updatingCameras || CameraBox.SelectedItem is not CameraOption option || option.Id == settings.CameraId )
			return;

		settings.CameraId = option.Id;
		settings.CameraName = option.Name;
		SaveSettings( option.Id is null ? "Watching any camera" : $"Watching {option.Name}" );
	}

	private sealed record CameraOption( string? Id, string? Name, string Label )
	{
		public override string ToString() => Label;
	}

	private void SaveSettings( string? message )
	{
		try
		{
			SettingsStore.Save( settings );
			if ( message is not null )
				SaveStatusText.Text = $"{message} at {DateTime.Now:t}.";
		}
		catch ( Exception ex ) when ( ex is IOException or UnauthorizedAccessException )
		{
			SaveStatusText.Text = $"Couldn't save settings: {ex.Message}";
		}
	}

	private void UpdateAccountUi()
	{
		SignOutButton.Visibility = session is null ? Visibility.Collapsed : Visibility.Visible;
		if ( session is not null )
			AccountStatusText.Text = $"Signed in as {session.Email}.";
		else if ( string.IsNullOrEmpty( AccountStatusText.Text ) || AccountStatusText.Text.StartsWith( "Signed" ) )
			AccountStatusText.Text = "Not signed in.";
	}

	private void UpdateServiceStatus()
	{
		ServiceControllerStatus? state;
		try
		{
			using var sc = new ServiceController( OnAirService.Name );
			state = sc.Status;
		}
		catch ( InvalidOperationException )
		{
			state = null;
		}

		ServiceStateText.Text = state switch
		{
			null => "Service not installed. Run scripts\\install-service.ps1 as administrator.",
			ServiceControllerStatus.Running => "Service running",
			{ } s => $"Service {s.ToString().ToLowerInvariant()}",
		};

		var status = state == ServiceControllerStatus.Running ? SettingsStore.LoadStatus() : null;
		if ( status is null )
		{
			ServiceDetailText.Text = "";
			return;
		}

		var lines = new List<string> { status.WebcamInUse ? "Webcam in use: devices should be on." : "Webcam not in use." };
		if ( status.Error is not null )
			lines.Add( status.Error );
		lines.AddRange( status.Devices.Where( d => d.Error is not null ).Select( d => $"{d.Name}: {d.Error}" ) );
		if ( DateTimeOffset.UtcNow - status.UpdatedAt > TimeSpan.FromMinutes( 2 ) )
			lines.Add( $"(Last update from the service was at {status.UpdatedAt.ToLocalTime():t}.)" );

		ServiceDetailText.Text = string.Join( Environment.NewLine, lines );
	}

	/// <summary>Disables the action buttons and shows a progress message until disposed.</summary>
	private IDisposable Busy( System.Windows.Controls.TextBlock target, string message )
	{
		target.Text = message;
		Mouse.OverrideCursor = Cursors.AppStarting;
		SetButtonsEnabled( false );
		return new Restore( () =>
		{
			Mouse.OverrideCursor = null;
			SetButtonsEnabled( true );
			if ( target.Text == message )
				target.Text = "";
		} );
	}

	private void SetButtonsEnabled( bool enabled )
	{
		busy = !enabled;
		SignInButton.IsEnabled = enabled;
		SignOutButton.IsEnabled = enabled;
		TestButton.IsEnabled = enabled;
		UpdateRefreshUi();
	}

	private sealed class Restore( Action action ) : IDisposable
	{
		public void Dispose() => action();
	}
}
