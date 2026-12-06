using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public interface IWorkspacePlanDefaultsService
{
    WorkspacePlanDefaults Get(CancellationToken token);
}
