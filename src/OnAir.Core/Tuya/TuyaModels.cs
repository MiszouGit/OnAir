namespace OnAir.Core.Tuya;

public sealed record TuyaToken( string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt );

public sealed record TuyaDevice( string Id, string Name, string Type, bool? Online, bool? IsOn )
{
	/// <summary>Device types the "turnOnOff" control command works for.</summary>
	public bool SupportsOnOff => Type is "switch" or "light" or "fan";
}

public sealed record TuyaRegion( string Code, string Name )
{
	public static IReadOnlyList<TuyaRegion> All { get; } =
	[
		new( "us", "Americas" ),
		new( "eu", "Europe" ),
		new( "cn", "China" ),
		new( "in", "India" ),
	];

	public override string ToString() => $"{Name} ({Code.ToUpperInvariant()})";
}

public sealed class TuyaException( string code, string message ) : Exception( message )
{
	public const string FrequentlyInvoke = "FrequentlyInvoke";
	public const string Cooldown = "Cooldown";

	public string Code { get; } = code;

	/// <summary>True for rate-limit errors, where retrying with a new token won't help.</summary>
	public bool IsRateLimit => Code is FrequentlyInvoke or Cooldown;
}
