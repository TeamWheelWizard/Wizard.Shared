using WheelWizard.Shared.MessageTranslations;

namespace WheelWizard.WiiManagement.MiiManagement.Views;

public enum MiiNoticeKind
{
    Success,
    Warning,
    Danger,
}

/// <summary>A yes/no question. Without button texts the host uses its normal yes and no.</summary>
public sealed record MiiQuestion(string Title, string Extra)
{
    /// <summary>Texts for the yes and no buttons, where yes throws something away.</summary>
    public (string Yes, string No)? DestructiveButtons { get; init; }
}

/// <summary>What the Mii views need from the app around them.</summary>
public interface IMiiViewHost
{
    /// <summary>The console's MAC address, which new Miis are made with.</summary>
    string MacAddress { get; }

    void ShowNotice(string message, MiiNoticeKind kind = MiiNoticeKind.Success);

    Task<bool> AskAsync(MiiQuestion question);
}

public interface IMiiEditorHost : IMiiViewHost
{
    bool AnimationsEnabled { get; }

    /// <summary>Whether Miis wear their Santa hat in the editor during December.</summary>
    bool ShowSantaHat { get; set; }
}

public interface IMiiManagerHost : IMiiViewHost
{
    /// <summary>Whether a missing Mii database may be created.</summary>
    bool CanCreateDatabase { get; }

    void ShowError(OperationError error);

    Task ShowMessageAsync(MessageTranslation message);

    /// <summary>Lets the user pick Mii files. Each one is opened when its turn comes; empty when cancelled.</summary>
    Task<IReadOnlyList<Func<Stream>>> PickImportFilesAsync();

    // returns the destination name after the write completes, or null on cancellation
    Task<string?> ExportMiiAsync(string suggestedName, byte[] contents);
}

public static class MiiExportFile
{
    public static async Task WriteAsync(Stream destination, ReadOnlyMemory<byte> contents)
    {
        await using var stream = destination;
        if (stream.CanSeek)
        {
            stream.Position = 0;
            stream.SetLength(0);
        }
        await stream.WriteAsync(contents);
    }
}
