using PCSearch.Core.Services;
using PCSearch.JournalService;
using PCSearch.Windows.Ntfs;

IHost host = Host.CreateDefaultBuilder(args)
    .UseWindowsService(options => options.ServiceName = "PCSearch Journal Service")
    .ConfigureServices(services =>
    {
        services.AddSingleton<IVolumeDiscoveryService, WindowsVolumeDiscoveryService>();
        services.AddSingleton<IChangeJournalReader, NativeUsnJournalReader>();
        services.AddHostedService<JournalPipeWorker>();
    })
    .Build();

await host.RunAsync().ConfigureAwait(false);
