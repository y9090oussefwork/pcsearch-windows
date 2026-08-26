using Microsoft.Extensions.Logging;
using PCSearch.App.ViewModels;
using PCSearch.Organizer;

namespace PCSearch.App;

public sealed class OrganizerWindowFactory(
    IOrganizerService organizer,
    ILogger<OrganizerViewModel> logger)
{
    public OrganizerWindow Create(string rootPath) =>
        new(new OrganizerViewModel(rootPath, organizer, logger));
}
