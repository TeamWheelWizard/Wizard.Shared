using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using WheelWizard.CustomCharacters;
using WheelWizard.Shared.MessageTranslations;
using WheelWizard.WiiManagement.MiiManagement.Domain.Mii;

namespace WheelWizard.WiiManagement.MiiManagement.Views;

/// <summary>The user's Miis: select, favorite, duplicate, import, export and delete them. Editing is up to the host.</summary>
public partial class MiiManagerView : UserControl
{
    public ObservableCollection<MiiListRow> MiiRows { get; } = [];
    private readonly List<MiiListEntry> _miiEntries = [];

    private IMiiManagerHost Host { get; }

    private ICustomCharactersService CustomCharactersService { get; }

    private IMiiDbService MiiDbService { get; }

    private IMiiRepositoryService MiiRepositoryService { get; }

    /// <summary>The user wants to edit this Mii, or make a new one when it's null.</summary>
    public event Action<Mii?>? EditRequested;

    public MiiManagerView(
        IMiiManagerHost host,
        ICustomCharactersService customCharactersService,
        IMiiDbService miiDbService,
        IMiiRepositoryService miiRepositoryService
    )
    {
        Host = host;
        CustomCharactersService = customCharactersService;
        MiiDbService = miiDbService;
        MiiRepositoryService = miiRepositoryService;
        InitializeComponent();
        DataContext = this;

        var miiDbExists = MiiDbService.Exists();
        if (!miiDbExists)
        {
            if (Host.CanCreateDatabase)
            {
                var creationResult = MiiRepositoryService.ForceCreateDatabase();
                if (creationResult.IsFailure)
                {
                    Host.ShowError(creationResult.Error);
                    VisibleWhenNoDb.IsVisible = !miiDbExists;
                }
            }
            else
            {
                VisibleWhenDb.IsVisible = false;
                VisibleWhenNoDb.IsVisible = true;
            }
        }

        miiDbExists = MiiDbService.Exists();
        if (!miiDbExists)
            return;

        VisibleWhenDb.IsVisible = true;
        VisibleWhenNoDb.IsVisible = false;
        ReloadMiiList();
    }

    #region Multi and Single select

    private bool _isShiftPressed;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // Subscribe to keyboard events to track Shift key state
        KeyDown += MiiManagerView_KeyDown;
        KeyUp += MiiManagerView_KeyUp;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        // Unsubscribe from keyboard events when control is detached
        KeyDown -= MiiManagerView_KeyDown;
        KeyUp -= MiiManagerView_KeyUp;

        base.OnDetachedFromVisualTree(e);
    }

    private void MiiManagerView_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl))
            return;

        _isShiftPressed = true;
    }

    private void MiiManagerView_KeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl))
            return;

        _isShiftPressed = false;
    }

    #endregion

    private void ReloadMiiList()
    {
        _miiEntries.Clear();
        foreach (var mii in MiiDbService.GetAllMiis().OrderByDescending(m => m.IsFavorite))
        {
            _miiEntries.Add(new MiiListEntry(mii, isGlobal: mii.IsGlobal(Host.MacAddress)));
        }

        var count = _miiEntries.Count;
        ListItemCount.Text = count.ToString();

        if (count < 100)
            _miiEntries.Add(MiiListEntry.CreateAddEntry());

        RebuildRows();
        ChangeTopButtons();
    }

    private void RebuildRows()
    {
        MiiRows.Clear();
        for (var i = 0; i < _miiEntries.Count; i += 4)
        {
            var chunk = _miiEntries.Skip(i).Take(4).ToList();
            MiiRows.Add(new MiiListRow(chunk));
        }
    }

    private void ClearSelectedEntries()
    {
        foreach (var entry in _miiEntries)
            entry.IsSelected = false;
    }

    private void DeleteMii_OnClick(object? sender, RoutedEventArgs e) => DeleteMii(GetSelectedMiis());

    private void EditMii_OnClick(object? sender, RoutedEventArgs e) => EditMii(GetSelectedMiis()[0]);

    private void FavMii_OnClick(object? sender, RoutedEventArgs e) => ToggleFavorite(GetSelectedMiis());

    private async void ExportMii_OnClick(object? sender, RoutedEventArgs e) => await ExportMiisAsync(GetSelectedMiis());

    private void DuplicateMii_OnClick(object? sender, RoutedEventArgs e) => DuplicateMii(GetSelectedMiis());

    private async void ImportMii_OnClick(object? sender, RoutedEventArgs e)
    {
        var miiFiles = await Host.PickImportFilesAsync();
        if (miiFiles.Count == 0)
            return;
        foreach (var openFile in miiFiles)
        {
            using var miiData = new MemoryStream();
            await using (var stream = openFile())
                await stream.CopyToAsync(miiData);
            var result = MiiSerializer.Deserialize(miiData.ToArray());
            if (result.IsFailure)
            {
                Host.ShowNotice(
                    t("snackbar_error.mii_failure_deserialize", new { error = result.Error.Message })!,
                    MiiNoticeKind.Danger
                );
                return;
            }

            var mii = result.Value;

            //We duplicate to make sure it does not actually have the original MiiId
            var macAddress = "02:11:11:11:11:11";
            var saveResult = MiiDbService.AddToDatabase(mii, macAddress);
            if (saveResult.IsFailure)
            {
                Host.ShowNotice(
                    t("snackbar_error.mii_failure_save", new { error = saveResult.Error.Message })!,
                    MiiNoticeKind.Danger
                );
                return;
            }
        }

        ReloadMiiList();
    }

    private void MiiBlock_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MiiBlock { DataContext: MiiListEntry entry })
            return;

        if (entry.IsAddEntry)
        {
            ClearSelectedEntries();
            ChangeTopButtons();
            CreateNewMii();
            return;
        }

        if (!_isShiftPressed)
        {
            var shouldSelectThis = entry.IsSelected;
            foreach (var item in _miiEntries)
                item.IsSelected = false;

            entry.IsSelected = shouldSelectThis;
        }

        ChangeTopButtons();
    }

    private void FavoriteContextMenu_OnClick(object? sender, RoutedEventArgs e)
    {
        if (TryGetMenuMii(sender, out var mii))
            ToggleFavorite(ContextSelection(mii));
    }

    private void EditContextMenu_OnClick(object? sender, RoutedEventArgs e)
    {
        if (TryGetMenuMii(sender, out var mii))
            EditMii(mii);
    }

    private void DuplicateContextMenu_OnClick(object? sender, RoutedEventArgs e)
    {
        if (TryGetMenuMii(sender, out var mii))
            DuplicateMii(ContextSelection(mii));
    }

    private async void ExportContextMenu_OnClick(object? sender, RoutedEventArgs e)
    {
        if (TryGetMenuMii(sender, out var mii))
            await ExportMiisAsync(ContextSelection(mii));
    }

    private void DeleteContextMenu_OnClick(object? sender, RoutedEventArgs e)
    {
        if (TryGetMenuMii(sender, out var mii))
            DeleteMii(ContextSelection(mii));
    }

    private static bool TryGetMenuMii(object? sender, out Mii mii)
    {
        if (sender is MenuItem { CommandParameter: MiiListEntry { Mii: not null } entry })
        {
            mii = entry.Mii!;
            return true;
        }

        mii = null!;
        return false;
    }

    private void ToggleFavorite(Mii[] miis)
    {
        var allFavorite = miis.All(m => m.IsFavorite);

        foreach (var mii in miis)
        {
            mii.IsFavorite = !allFavorite;
            var result = MiiDbService.Update(mii);
            if (result.IsFailure)
            {
                Host.ShowNotice(
                    t("snackbar_error.mii_failure_update", new { error = result.Error.Message })!,
                    MiiNoticeKind.Danger
                );
                return;
            }
        }

        ReloadMiiList();
    }

    private async Task ExportMiisAsync(Mii[] miis)
    {
        if (!ExportMiisButton.IsEnabled)
            return;

        if (miis.Length == 0)
        {
            Host.ShowNotice(t("snackbar_warning.no_mii_export"), MiiNoticeKind.Warning);
            return;
        }

        ExportMiisButton.IsEnabled = false;
        try
        {
            foreach (var selected in miis)
            {
                var result = MiiDbService.GetByAvatarId(selected.MiiId);
                if (result.IsFailure)
                {
                    Host.ShowNotice(t("snackbar_error.mii_failure_get", new { error = result.Error.Message })!, MiiNoticeKind.Danger);
                    continue;
                }

                var mii = result.Value;
                var data = MiiSerializer.Serialize(mii);
                if (data.IsFailure)
                {
                    Host.ShowNotice(t("snackbar_error.mii_failure_serialize", new { error = data.Error.Message })!, MiiNoticeKind.Danger);
                    continue;
                }

                var name = ReplaceInvalidFileNameChars(CustomCharactersService.NormalizeToAscii(mii.Name.ToString()));
                var fileName = await Host.ExportMiiAsync(name, data.Value);
                if (fileName == null)
                    break;
                Host.ShowNotice(t("snackbar_success.saved_mii", new { name = mii.Name, fileName }) ?? "Saved Mii successfully");
            }
        }
        catch (OperationCanceledException)
        {
            // some file pickers signal cancellation with an exception
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Host.ShowNotice(t("snackbar_error.mii_failure_save", new { error = ex.Message })!, MiiNoticeKind.Danger);
        }
        finally
        {
            ExportMiisButton.IsEnabled = true;
        }
    }

    public static string ReplaceInvalidFileNameChars(string filename)
    {
        var invalid = new Testably.Abstractions.RealFileSystem().Path.GetInvalidFileNameChars();
        return string.Join("_", filename.Split(invalid, StringSplitOptions.RemoveEmptyEntries));
    }

    private async void DeleteMii(Mii[] miis)
    {
        if (miis.Length == 0)
        {
            Host.ShowNotice(t("snackbar_warning.no_mii_delete"), MiiNoticeKind.Warning);
            return;
        }

        // TODO: add a check that you cant remove a Mii that is in use by a licence,
        // I have no idea how tho

        if (miis.Any(mii => mii.IsFavorite))
        {
            await Host.ShowMessageAsync(MessageTranslation.Warning_CantDeleteFavMii);
            return;
        }

        var mainText = t("question.sure_delete.title_miis", new { amount = miis.Length }) ?? $"Delete {miis.Length}?";
        var successMessage = t("snackbar_success.deleted_miis", new { amount = miis.Length }) ?? $"Deleted {miis.Length}";
        if (miis.Length == 1)
        {
            mainText = t("question.sure_delete.title", new { name = miis[0].Name }) ?? $"Delete {miis[0].Name}?";
            successMessage = t("snackbar_success.deleted", new { name = miis[0].Name }) ?? $"Deleted {miis[0].Name}";
        }

        var result = await Host.AskAsync(new MiiQuestion(mainText, t("question.sure_delete.extra")));
        if (!result)
            return;

        foreach (var mii in miis)
        {
            MiiDbService.Remove(mii.MiiId);
        }

        ReloadMiiList();
        Host.ShowNotice(successMessage);
    }

    // The editor saves the Mii itself and comes back here.
    private void EditMii(Mii mii) => EditRequested?.Invoke(mii);

    private void CreateNewMii() => EditRequested?.Invoke(null);

    private void DuplicateMii(Mii[] miis)
    {
        //assuming the mac address is already set correctly
        var macAddress = Host.MacAddress;
        foreach (var mii in miis)
        {
            var result = MiiDbService.AddToDatabase(mii, macAddress);
            if (!result.IsFailure)
                continue;

            Host.ShowNotice(
                t("snackbar_error.mii_failure_duplicate", new { error = result.Error.Message })!,
                MiiNoticeKind.Danger
            );
            return;
        }

        var successMessage = t("snackbar_success.created_duplicates_miis", new { amount = miis.Length })!;
        if (miis.Length == 1)
            successMessage = t("snackbar_success.created_duplicate", new { name = miis[0].Name })!;

        ReloadMiiList();
        Host.ShowNotice(successMessage);
    }

    private Mii[] GetSelectedMiis()
    {
        return _miiEntries.Where(entry => entry is { IsSelected: true, Mii: not null }).Select(entry => entry.Mii!).ToArray();
    }

    private void ChangeTopButtons()
    {
        var selectedMiis = GetSelectedMiis();

        if (selectedMiis.Length == 0)
        {
            DeleteMiisButton.IsVisible = false;
            ExportMiisButton.IsVisible = false;
            EditMiisButton.IsVisible = false;
            DuplicateMiisButton.IsVisible = false;
            ImportMiiButton.IsVisible = true;
            FavoriteMiiButton.IsVisible = false;
            return;
        }

        FavoriteMiiButton.IsVisible = true;
        EditMiisButton.IsVisible = selectedMiis.Length == 1;
        ImportMiiButton.IsVisible = false;
        DeleteMiisButton.IsVisible = true;
        ExportMiisButton.IsVisible = true;
        DuplicateMiisButton.IsVisible = true;

        FavoriteMiiButton.Classes.Remove("UnFav");
        if (selectedMiis.All(mii => mii.IsFavorite))
            FavoriteMiiButton.Classes.Add("UnFav");
    }

    private Mii[] ContextSelection(Mii mii)
    {
        var selectedMiis = GetSelectedMiis();
        return selectedMiis.Contains(mii) ? selectedMiis : [mii];
    }

    public sealed class MiiListRow(List<MiiListEntry> items)
    {
        public IReadOnlyList<MiiListEntry> Items { get; } = items;
    }

    public sealed class MiiListEntry(Mii? mii, bool isAddEntry = false, bool isGlobal = false) : INotifyPropertyChanged
    {
        private bool _isSelected;

        public Mii? Mii { get; } = mii;
        public bool IsAddEntry { get; } = isAddEntry;
        public bool IsGlobal { get; } = isGlobal;
        public bool HasMii => Mii != null;
        public string SelectionGroup { get; } = Guid.NewGuid().ToString("N");
        public string FavoriteActionHeader => Mii?.IsFavorite == true ? t("action.unfavorite") : t("action.favorite");

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                    return;

                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public static MiiListEntry CreateAddEntry() => new(null, true);

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
