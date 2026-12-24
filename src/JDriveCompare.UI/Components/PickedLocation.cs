using JDriveCompare.Core.Sources;
using JDriveCompare.UI.Services;

namespace JDriveCompare.UI.Components;

public sealed record PickedLocation(SourceOption? Option, string Path)
{
    public bool IsValid => Option != null && (Option.Source.IsRemote || !string.IsNullOrWhiteSpace(Path));
    public Location ToLocation() => new(Option!.Source, Path);
}
