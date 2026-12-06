using OnAir.Core.Settings;
using OnAir.Core.Tuya;
using OnAir.Core.Webcam;

namespace OnAir.Service;

/// <summary>
/// Polls the webcam state every couple of seconds and switches the selected SmartLife devices to match.
/// Picks up changes to settings.json without a restart, retries failed commands with backoff,
/// and turns everything it switched on back off when the service stops.
/// </summary>
public sealed class OnAirWorker(TuyaClient client, ILogger<OnAirWorker> log) : BackgroundService
{
	private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds( 2 );
	private static readonly TimeSpan StatusHeartbeat = TimeSpan.FromSeconds( 30 );
	private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes( 2 );

	/// <summary>How long the camera must stay powered (with no consent-store record) before it counts as in use.</summary>
	private static readonly TimeSpan PowerOnConfirmation = TimeSpan.FromSeconds( 3 );

	private readonly Dictionary<string, TrackedDevice> devices = [];

	private OnAirSettings settings = new();
	private DateTime settingsStamp;
	private string? sessionKey;
	private TuyaSession? session;
	private string? accountError;
	private bool webcamInUse;
	private DateTimeOffset? cameraPoweredSince;

	private string? lastStatusJson;
	private DateTimeOffset lastStatusWrite;

	protected override async Task ExecuteAsync( CancellationToken stoppingToken )
	{
		log.LogInformation( "OnAir started. Settings: {Path}", SettingsStore.SettingsPath );

		using var timer = new PeriodicTimer( PollInterval );
		try
		{
			do
			{
				try
				{
					await TickAsync( stoppingToken );
				}
				catch ( Exception ex ) when ( !stoppingToken.IsCancellationRequested )
				{
					log.LogError( ex, "Unexpected error while polling" );
				}
			}
			while ( await timer.WaitForNextTickAsync( stoppingToken ) );
		}
		catch ( OperationCanceledException ) when ( stoppingToken.IsCancellationRequested )
		{
		}

		await TurnEverythingOffAsync();
	}

	private async Task TickAsync( CancellationToken ct )
	{
		ReloadSettingsIfChanged();
		UpdateWebcamState();

		var selected = settings.Devices.ToDictionary( d => d.Id );
		foreach ( var d in settings.Devices )
		{
			if ( !devices.TryGetValue( d.Id, out var tracked ) )
				devices[d.Id] = tracked = new TrackedDevice( d.Id );
			tracked.Name = d.Name;
		}

		var now = DateTimeOffset.UtcNow;
		var pending = new List<Task>();
		foreach ( var device in devices.Values.ToList() )
		{
			var isSelected = selected.ContainsKey( device.Id );

			// A device that was deselected gets switched off if we turned it on, then forgotten.
			if ( !isSelected && device.IsOn != true )
			{
				devices.Remove( device.Id );
				continue;
			}

			var desired = isSelected && webcamInUse;
			if ( desired != device.Desired )
			{
				device.Desired = desired;
				device.RetryAt = DateTimeOffset.MinValue;
			}

			if ( device.IsOn != desired && now >= device.RetryAt )
				pending.Add( ApplyAsync( device, desired, ct ) );
		}

		if ( pending.Count > 0 )
		{
			log.LogInformation( "Webcam {State}; switching {Count} device(s)", webcamInUse ? "in use" : "off", pending.Count );
			await Task.WhenAll( pending );
		}

		WriteStatus();
	}

	private void UpdateWebcamState()
	{
		var reading = WebcamMonitor.Read( settings.CameraId, settings.CameraName );
		if ( !reading.InUse || reading.FromConsentStore )
		{
			cameraPoweredSince = null;
			webcamInUse = reading.InUse;
			return;
		}

		// Power-state only: ignore brief wake-ups from apps probing the camera.
		var now = DateTimeOffset.UtcNow;
		cameraPoweredSince ??= now;
		webcamInUse = webcamInUse || now - cameraPoweredSince >= PowerOnConfirmation;
	}

	private async Task ApplyAsync( TrackedDevice device, bool on, CancellationToken ct )
	{
		if ( session is null )
		{
			device.Error = accountError ?? "No SmartLife account configured.";
			device.RetryAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds( 30 );
			return;
		}

		try
		{
			await session.SetPowerAsync( device.Id, on, ct );
			device.IsOn = on;
			device.Error = null;
			device.Failures = 0;
			log.LogInformation( "Turned {Name} {State}", device.Name, on ? "on" : "off" );
		}
		catch ( Exception ex ) when ( !ct.IsCancellationRequested )
		{
			device.Failures++;
			var backoff = TimeSpan.FromSeconds( Math.Min( 5 * Math.Pow( 2, device.Failures - 1 ), MaxBackoff.TotalSeconds ) );
			device.RetryAt = DateTimeOffset.UtcNow + backoff;
			device.Error = ex.Message;
			log.LogWarning( "Couldn't turn {Name} {State} (attempt {Attempt}, retrying in {Backoff}s): {Error}",
				device.Name, on ? "on" : "off", device.Failures, backoff.TotalSeconds, ex.Message );
		}
	}

	private async Task TurnEverythingOffAsync()
	{
		var on = devices.Values.Where( d => d.IsOn == true ).ToList();
		if ( on.Count == 0 || session is null )
			return;

		log.LogInformation( "Stopping; turning off {Count} device(s)", on.Count );
		using var cts = new CancellationTokenSource( TimeSpan.FromSeconds( 15 ) );
		await Task.WhenAll( on.Select( d => ApplyAsync( d, false, cts.Token ) ) );
		WriteStatus( force: true );
	}

	private void ReloadSettingsIfChanged()
	{
		var stamp = File.Exists( SettingsStore.SettingsPath ) ? File.GetLastWriteTimeUtc( SettingsStore.SettingsPath ) : DateTime.MinValue;
		if ( stamp == settingsStamp )
			return;

		try
		{
			settings = SettingsStore.Load();
			settingsStamp = stamp;
		}
		catch ( Exception ex )
		{
			log.LogWarning( "Couldn't read settings, will retry: {Error}", ex.Message );
			return;
		}

		log.LogInformation( "Settings loaded: {Count} device(s) selected", settings.Devices.Count );

		// Only start a new session when the account (or the token the config app signed in with) changed.
		var key = $"{settings.Region}|{settings.Email}|{settings.ProtectedPassword}|{settings.Token?.AccessToken}";
		if ( key == sessionKey )
			return;

		sessionKey = key;
		session = null;
		accountError = null;
		if ( !settings.HasAccount )
		{
			accountError = "No SmartLife account configured. Sign in with OnAir Settings.";
			return;
		}

		try
		{
			var password = PasswordProtector.Unprotect( settings.ProtectedPassword! );
			session = new TuyaSession( client, settings.Region, settings.Email!, password, settings.Token );
		}
		catch ( Exception ex )
		{
			accountError = "Couldn't decrypt the saved password. Sign in again with OnAir Settings.";
			log.LogError( ex, "Couldn't decrypt saved password" );
		}
	}

	private void WriteStatus( bool force = false )
	{
		var status = new ServiceStatus(
			DateTimeOffset.MinValue,
			webcamInUse,
			accountError,
			devices.Values.Select( d => new DeviceStatus( d.Id, d.Name, d.IsOn, d.Error ) ).ToList() );

		// Only touch the file when something changed, plus a periodic heartbeat so the UI can tell we're alive.
		var json = SettingsStore.Serialize( status );
		var now = DateTimeOffset.UtcNow;
		if ( !force && json == lastStatusJson && now - lastStatusWrite < StatusHeartbeat )
			return;

		try
		{
			SettingsStore.SaveStatus( status with { UpdatedAt = now } );
			lastStatusJson = json;
			lastStatusWrite = now;
		}
		catch ( Exception ex )
		{
			log.LogWarning( "Couldn't write status file: {Error}", ex.Message );
		}
	}

	private sealed class TrackedDevice( string id )
	{
		public string Id { get; } = id;
		public string Name { get; set; } = id;

		/// <summary>Last state we successfully set; null until the first command after startup.</summary>
		public bool? IsOn { get; set; }

		public bool? Desired { get; set; }
		public DateTimeOffset RetryAt { get; set; }
		public int Failures { get; set; }
		public string? Error { get; set; }
	}
}
