using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace OnAir.Core.Tuya;

/// <summary>
/// Thin client for the (legacy) Tuya "homeassistant" cloud API used by the Smart Life app.
/// Stateless: callers pass the region and access token. See <see cref="TuyaSession"/> for token management.
/// </summary>
public sealed class TuyaClient(HttpClient http)
{
	private const string BizType = "smart_life";
	private const string From = "tuya";

	public async Task<TuyaToken> LoginAsync( string region, string email, string password, CancellationToken ct = default )
	{
		using var content = new FormUrlEncodedContent( new Dictionary<string, string>
		{
			["userName"] = email,
			["password"] = password,
			["countryCode"] = region.ToUpperInvariant(),
			["bizType"] = BizType,
			["from"] = From,
		} );

		using var response = await http.PostAsync( Url( region, "auth.do" ), content, ct );
		return await ReadTokenAsync( response, ct );
	}

	public async Task<TuyaToken> RefreshAsync( string region, string refreshToken, CancellationToken ct = default )
	{
		var url = Url( region, $"access.do?grant_type=refresh_token&refresh_token={Uri.EscapeDataString( refreshToken )}" );
		using var response = await http.GetAsync( url, ct );
		return await ReadTokenAsync( response, ct );
	}

	public async Task<IReadOnlyList<TuyaDevice>> DiscoverDevicesAsync( string region, string accessToken, CancellationToken ct = default )
	{
		using var doc = await SkillAsync( region, "discovery", "discovery", new { accessToken }, ct );

		var devices = new List<TuyaDevice>();
		if ( doc.RootElement.TryGetProperty( "payload", out var payload )
			&& payload.ValueKind == JsonValueKind.Object
			&& payload.TryGetProperty( "devices", out var list )
			&& list.ValueKind == JsonValueKind.Array )
		{
			foreach ( var d in list.EnumerateArray() )
			{
				var data = d.TryGetProperty( "data", out var x ) ? x : default;
				var id = GetString( d, "id" );
				if ( string.IsNullOrEmpty( id ) )
					continue;

				devices.Add( new TuyaDevice(
					id,
					GetString( d, "name" ) ?? "(unnamed)",
					GetString( d, "dev_type" ) ?? "unknown",
					GetBool( data, "online" ),
					GetBool( data, "state" ) ) );
			}
		}

		return devices;
	}

	public async Task SetPowerAsync( string region, string accessToken, string deviceId, bool on, CancellationToken ct = default )
	{
		using var _ = await SkillAsync( region, "turnOnOff", "control", new { accessToken, devId = deviceId, value = on ? 1 : 0 }, ct );
	}

	private async Task<JsonDocument> SkillAsync( string region, string name, string ns, object payload, CancellationToken ct )
	{
		var body = new { header = new { name, @namespace = ns, payloadVersion = 1 }, payload };

		// Send with an explicit Content-Length rather than chunked encoding; the legacy endpoint is fussy.
		using var content = new StringContent( JsonSerializer.Serialize( body ), Encoding.UTF8 );
		content.Headers.ContentType = new MediaTypeHeaderValue( "application/json" );

		using var response = await http.PostAsync( Url( region, "skill" ), content, ct );
		response.EnsureSuccessStatusCode();

		var doc = await JsonDocument.ParseAsync( await response.Content.ReadAsStreamAsync( ct ), cancellationToken: ct );
		var header = doc.RootElement.TryGetProperty( "header", out var h ) ? h : default;
		var code = GetString( header, "code" ) ?? "NoHeader";
		if ( code != "SUCCESS" )
		{
			var message = GetString( header, "msg" );
			doc.Dispose();
			throw new TuyaException( code, message is null ? $"SmartLife returned '{code}'." : $"{message} ({code})" );
		}

		return doc;
	}

	private static async Task<TuyaToken> ReadTokenAsync( HttpResponseMessage response, CancellationToken ct )
	{
		response.EnsureSuccessStatusCode();
		using var doc = await JsonDocument.ParseAsync( await response.Content.ReadAsStreamAsync( ct ), cancellationToken: ct );
		var root = doc.RootElement;

		var access = GetString( root, "access_token" );
		var refresh = GetString( root, "refresh_token" );
		if ( string.IsNullOrEmpty( access ) || string.IsNullOrEmpty( refresh ) )
		{
			throw new TuyaException(
				GetString( root, "responseStatus" ) ?? "AuthFailed",
				GetString( root, "errorMsg" ) ?? "SmartLife sign-in failed." );
		}

		var expiresIn = root.TryGetProperty( "expires_in", out var e ) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32( out var s ) ? s : 3600;
		return new TuyaToken( access, refresh, DateTimeOffset.UtcNow.AddSeconds( expiresIn ) );
	}

	private static string Url( string region, string path ) => $"https://px1.tuya{region.ToLowerInvariant()}.com/homeassistant/{path}";

	private static string? GetString( JsonElement e, string name ) =>
		e.ValueKind == JsonValueKind.Object && e.TryGetProperty( name, out var v ) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

	private static bool? GetBool( JsonElement e, string name )
	{
		if ( e.ValueKind != JsonValueKind.Object || !e.TryGetProperty( name, out var v ) )
			return null;

		return v.ValueKind switch
		{
			JsonValueKind.True => true,
			JsonValueKind.False => false,
			JsonValueKind.String => bool.TryParse( v.GetString(), out var b ) ? b : null,
			_ => null,
		};
	}
}
