using Microsoft.Extensions.Logging.EventLog;
using OnAir.Core.Settings;
using OnAir.Core.Tuya;
using OnAir.Service;

var builder = Host.CreateApplicationBuilder( args );

builder.Services.AddWindowsService( o => o.ServiceName = OnAirService.Name );
builder.Services.Configure<EventLogSettings>( s => s.SourceName = OnAirService.Name );

builder.Services.AddSingleton( _ => new HttpClient { Timeout = TimeSpan.FromSeconds( 20 ) } );
builder.Services.AddSingleton<TuyaClient>();
builder.Services.AddHostedService<OnAirWorker>();

builder.Build().Run();
