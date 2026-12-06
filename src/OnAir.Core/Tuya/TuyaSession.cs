namespace OnAir.Core.Tuya;

/// <summary>
/// One signed-in SmartLife account. Keeps the access token fresh: refreshes it before it expires,
/// and falls back to a full sign-in (rate limited to one a minute, as Tuya requires) if refreshing fails.
/// </summary>
public sealed class TuyaSession(TuyaClient client, string region, string email, string password, TuyaToken? token = null)
{
	private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes( 10 );
	private static readonly TimeSpan LoginCooldown = TimeSpan.FromSeconds( 65 );

	private readonly SemaphoreSlim gate = new( 1, 1 );
	private DateTimeOffset lastLoginAttempt = DateTimeOffset.MinValue;

	public string Region { get; } = region;
	public string Email { get; } = email;
	public TuyaToken? Token { get; private set; } = token;

	/// <summary>Raised whenever a new token is obtained, so callers can persist it.</summary>
	public event Action<TuyaToken>? TokenChanged;

	public async Task SignInAsync( CancellationToken ct = default )
	{
		await gate.WaitAsync( ct );
		try
		{
			await LoginAsync( ct );
		}
		finally
		{
			gate.Release();
		}
	}

	public Task<IReadOnlyList<TuyaDevice>> GetDevicesAsync( CancellationToken ct = default ) =>
		CallAsync( t => client.DiscoverDevicesAsync( Region, t, ct ), ct );

	public Task SetPowerAsync( string deviceId, bool on, CancellationToken ct = default ) =>
		CallAsync( async t =>
		{
			await client.SetPowerAsync( Region, t, deviceId, on, ct );
			return true;
		}, ct );

	private async Task<T> CallAsync<T>( Func<string, Task<T>> call, CancellationToken ct )
	{
		var accessToken = await GetAccessTokenAsync( ct );
		try
		{
			return await call( accessToken );
		}
		catch ( TuyaException ex ) when ( !ex.IsRateLimit )
		{
			// The token may have been revoked server-side; get a new one and try once more.
			if ( Token?.AccessToken == accessToken )
				Token = Token with { ExpiresAt = DateTimeOffset.MinValue };

			return await call( await GetAccessTokenAsync( ct ) );
		}
	}

	private async Task<string> GetAccessTokenAsync( CancellationToken ct )
	{
		await gate.WaitAsync( ct );
		try
		{
			if ( Token is { } current && DateTimeOffset.UtcNow + RefreshMargin < current.ExpiresAt )
				return current.AccessToken;

			if ( Token is { } stale )
			{
				try
				{
					SetToken( await client.RefreshAsync( Region, stale.RefreshToken, ct ) );
					return Token!.AccessToken;
				}
				catch ( Exception ) when ( !ct.IsCancellationRequested )
				{
					// Refresh token rejected or expired; fall through to a full sign-in.
				}
			}

			await LoginAsync( ct );
			return Token!.AccessToken;
		}
		finally
		{
			gate.Release();
		}
	}

	private async Task LoginAsync( CancellationToken ct )
	{
		var wait = lastLoginAttempt + LoginCooldown - DateTimeOffset.UtcNow;
		if ( wait > TimeSpan.Zero )
			throw new TuyaException( TuyaException.Cooldown, $"SmartLife only allows one sign-in per minute. Try again in {wait.TotalSeconds:0}s." );

		lastLoginAttempt = DateTimeOffset.UtcNow;
		SetToken( await client.LoginAsync( Region, Email, password, ct ) );
	}

	private void SetToken( TuyaToken token )
	{
		Token = token;
		TokenChanged?.Invoke( token );
	}
}
