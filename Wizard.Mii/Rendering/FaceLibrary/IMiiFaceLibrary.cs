namespace WheelWizard.MiiRendering.FaceLibrary;

/// <summary>
/// Supplied by the host app, which knows where the user's game files are. Every Mii on screen asks each frame, so
/// implementations keep the result (failures too).
/// </summary>
public interface IMiiFaceLibrary
{
    /// <summary>The Wii face library from the user's game files, see <see cref="RflResource.FromArchive"/>.</summary>
    OperationResult<RflResource> Load();
}
