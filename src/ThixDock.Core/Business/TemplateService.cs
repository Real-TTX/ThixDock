using ThixDock.Core.Infrastructure;
using ThixDock.Core.Models;

namespace ThixDock.Core.Business;

/// <summary>
/// The templates: saved "run a container" configurations (image, ports, variables, volumes …) – list, create, change, delete, run. Synced through
/// the cloud: the same templates on every computer.
/// </summary>
public static class TemplateService
{
    public const int MaxNameLength = 80;

    public static IReadOnlyList<RunTemplate> List() => DockStore.Load<RunTemplate>();

    public static RunTemplate? Get(Guid id) => DockStore.Find<RunTemplate>(id);

    public static RunTemplate Create(string name, string description, RunSpec spec)
    {
        var (checkedName, checkedSpec) = Validate(name, spec, null);
        var now = AppClock.Stamp();
        var template = new RunTemplate { Name = checkedName, Description = description.Trim(), Spec = checkedSpec, CreateDate = now, UpdateDate = now };
        DockStore.Save(template);
        DataEvents.Raise(EntityKind.Template, template.Id);
        return template;
    }

    public static RunTemplate Update(Guid id, string name, string description, RunSpec spec)
    {
        var existing = Get(id) ?? throw new BusinessException(T("Diese Vorlage gibt es nicht mehr.", "This template no longer exists."));
        var (checkedName, checkedSpec) = Validate(name, spec, id);
        var template = existing with { Name = checkedName, Description = description.Trim(), Spec = checkedSpec, UpdateDate = AppClock.Stamp() };
        DockStore.Save(template);
        DataEvents.Raise(EntityKind.Template, id);
        return template;
    }

    public static void Delete(Guid id)
    {
        if (Get(id) is null)
        {
            throw new BusinessException(T("Diese Vorlage gibt es nicht mehr.", "This template no longer exists."));
        }

        DockStore.Delete(EntityKind.Template, id, AppClock.Stamp(), keepTombstone: true);
        DataEvents.Raise(EntityKind.Template, id);
    }

    /// <summary>Starts a container from a template on the chosen engine.</summary>
    public static Task<string> RunAsync(Guid id, IProgress<PullProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var template = Get(id) ?? throw new BusinessException(T("Diese Vorlage gibt es nicht mehr.", "This template no longer exists."));
        return ContainerService.RunAsync(template.Spec, progress, cancellationToken);
    }

    private static (string Name, RunSpec Spec) Validate(string name, RunSpec spec, Guid? id)
    {
        name = name.Trim();
        if (name.Length == 0)
        {
            throw new BusinessException(T("Bitte einen Namen für die Vorlage angeben.", "Please enter a name for the template."), "TemplateName");
        }

        if (name.Length > MaxNameLength)
        {
            throw new BusinessException(F("Der Name ist zu lang (höchstens {0} Zeichen).", "The name is too long (at most {0} characters).", MaxNameLength), "TemplateName");
        }

        if (List().Any(other => other.Id != id && string.Equals(other.Name, name, StringComparison.CurrentCultureIgnoreCase)))
        {
            throw new BusinessException(F("Eine Vorlage „{0}“ gibt es schon.", "A template “{0}” already exists.", name), "TemplateName");
        }

        return (name, ContainerService.Validate(spec, forTemplate: true));
    }
}
