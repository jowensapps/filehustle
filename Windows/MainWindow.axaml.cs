using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FileHustle.Data;
using FileHustle.Net;
using FileHustle.Views;

namespace FileHustle;

public partial class MainWindow : Window
{
    private Peer? _nicknameTargetPeer;

    // Captured from the row Button's own Flyout property (Button.Flyout is
    // its own direct CLR property, not the generic FlyoutBase attached
    // property — FlyoutBase.GetAttachedFlyout(button) always returns null
    // for it; a prior version of this fix used that and silently did
    // nothing). Tracking the row button itself, not just its Flyout, so
    // ClosePeerFlyout can re-read the CURRENT Flyout at close time too.
    private FlyoutBase? _openPeerFlyout;
    private Button? _openPeerRowButton;

    private void OnPeerRowClicked(object? sender, RoutedEventArgs e)
    {
        _openPeerRowButton = (Button)sender!;
        _openPeerFlyout = _openPeerRowButton.Flyout;
    }

    /// Button.Flyout auto-opens on click but doesn't auto-close for a
    /// Button clicked inside its own content, so every item in that menu
    /// needs to close it explicitly before doing anything else. Re-reads
    /// the row's Flyout fresh rather than trusting only the reference
    /// captured when the menu opened, and closes both — the peer list can
    /// replace a row's bound Peer between the menu opening and an item in
    /// it being clicked (see the value-equality check in
    /// PeerDiscovery.OnAnswerReceived, added to make this rare), which
    /// regenerates that row's container and its Flyout object, orphaning
    /// whatever reference was captured at open time.
    private void ClosePeerFlyout()
    {
        var current = _openPeerRowButton?.Flyout;
        _openPeerFlyout?.Hide();
        if (current != null && !ReferenceEquals(current, _openPeerFlyout)) current.Hide();
        _openPeerFlyout = null;
        _openPeerRowButton = null;
    }

    public MainWindow()
    {
        InitializeComponent();

        DeviceNameText.Text = DeviceIdentity.Name;

        PeersList.ItemsSource = PeerDiscovery.Peers;
        HistoryList.ItemsSource = TransferHistoryStore.Entries;

        PeerDiscovery.Peers.CollectionChanged += (_, _) =>
        {
            var none = PeerDiscovery.Peers.Count == 0;
            NoPeersText.IsVisible = none;
            FirewallHintText.IsVisible = none;
        };
        TransferHistoryStore.Entries.CollectionChanged += (_, _) => NoHistoryText.IsVisible = TransferHistoryStore.Entries.Count == 0;

        TransferServer.IncomingRequestChanged += OnIncomingRequestChanged;
        TransferServer.ReceiveProgressChanged += OnReceiveProgressChanged;

        Opened += async (_, _) =>
        {
            var port = TransferServer.Start();
            PeerDiscovery.StartAdvertising(port);
            PeerDiscovery.StartBrowsing();
            PeerDiscovery.Start();

            if (!PrivacyPolicyState.HasSeenPrivacyPolicy)
            {
                await new PrivacyPolicyWindow().ShowDialog(this);
            }

            if (!TutorialState.HasSeenTutorial)
            {
                await new TutorialWindow().ShowDialog(this);
            }
        };
        Closing += (_, _) =>
        {
            TransferServer.Stop();
            PeerDiscovery.Stop();
            TransferServer.ClearReceivedFiles();
        };
    }

    private void OnIncomingRequestChanged(TransferHeader? header)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (header == null)
            {
                IncomingOverlay.IsVisible = false;
                return;
            }

            IncomingTitleText.Text = $"{header.SenderName} wants to send you";
            IncomingItemsList.ItemsSource = header.Items.Select(i => (i.IsFolder ? "📁 " : "") + i.Name).ToList();
            IncomingSizeText.Text = ByteFormat.Format(header.TotalBytes);
            IncomingOverlay.IsVisible = true;
        });
    }

    // Bumped on every new receive so a stale "Received ✓" auto-hide timer
    // from a previous transfer can't hide the card for a newer one.
    private int _receiveGeneration;

    private void OnReceiveProgressChanged(TransferServer.ReceiveProgress p)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            switch (p.Phase)
            {
                case TransferServer.ReceivePhase.Receiving:
                    if (!ReceivingOverlay.IsVisible) _receiveGeneration++;
                    ReceivingCard.ShowProgress($"Receiving from {p.SenderName}", p.BytesReceived, p.TotalBytes);
                    ReceivingOverlay.IsVisible = true;
                    break;

                case TransferServer.ReceivePhase.Completed:
                    ReceivingCard.ShowDone($"Received from {p.SenderName}", "Use Save as… in Recent Transfers to keep it");
                    ReceivingOverlay.IsVisible = true;
                    var generation = _receiveGeneration;
                    await Task.Delay(1800);
                    if (generation == _receiveGeneration) HideReceivingOverlay();
                    break;

                case TransferServer.ReceivePhase.Failed:
                    HideReceivingOverlay();
                    ShowError($"The transfer from {p.SenderName} was interrupted before it finished.", "Transfer failed");
                    break;
            }
        });
    }

    private void HideReceivingOverlay()
    {
        ReceivingOverlay.IsVisible = false;
        ReceivingCard.Reset();
    }

    private void OnAcceptClicked(object? sender, RoutedEventArgs e) => TransferServer.Respond(true);

    private void OnDeclineClicked(object? sender, RoutedEventArgs e) => TransferServer.Respond(false);

    private void OnErrorOkClicked(object? sender, RoutedEventArgs e) => ErrorOverlay.IsVisible = false;

    private void OnAboutClicked(object? sender, RoutedEventArgs e) => new AboutWindow().ShowDialog(this);

    /// A peer's broadcast Name regenerates every launch (see DeviceIdentity),
    /// so this lets you attach a stable nickname to its Id instead — the
    /// only way to actually recognize the same device across sessions.
    private void OnSetNicknameClicked(object? sender, RoutedEventArgs e)
    {
        var peer = (Peer)((Button)sender!).Tag!;
        _nicknameTargetPeer = peer;
        NicknamePromptText.Text = $"Give {peer.Name} a name you'll recognize next time — its broadcast name changes every launch.";
        NicknameTextBox.Text = PeerNicknames.Nickname(peer.Id) ?? "";
        ClosePeerFlyout();
        NicknameOverlay.IsVisible = true;
    }

    private void OnNicknameSaveClicked(object? sender, RoutedEventArgs e)
    {
        if (_nicknameTargetPeer != null)
        {
            PeerNicknames.SetNickname(_nicknameTargetPeer.Id, NicknameTextBox.Text);
            RefreshPeersList();
        }
        NicknameOverlay.IsVisible = false;
    }

    private void OnNicknameClearClicked(object? sender, RoutedEventArgs e)
    {
        if (_nicknameTargetPeer != null)
        {
            PeerNicknames.SetNickname(_nicknameTargetPeer.Id, null);
            RefreshPeersList();
        }
        NicknameOverlay.IsVisible = false;
    }

    private void OnNicknameCancelClicked(object? sender, RoutedEventArgs e) => NicknameOverlay.IsVisible = false;

    /// Peer is a plain record with no change notification, so DisplayName/
    /// HasNickname bindings won't pick up a nickname edit on their own —
    /// force a rebind by reassigning ItemsSource.
    private void RefreshPeersList()
    {
        PeersList.ItemsSource = null;
        PeersList.ItemsSource = PeerDiscovery.Peers;
    }

    /// Received files land in FileHustle's own Documents subfolder with no
    /// obvious way to actually use them — this lets the user copy the
    /// item(s) out to wherever they actually want them, rather than
    /// silently opening the first one with its default app. A transfer
    /// with a single file gets a normal save-file picker; a transfer with
    /// a folder or multiple items gets a destination-folder picker and
    /// every item is copied into it (a multi-file transfer has no single
    /// "the" filename to hand the OS's save dialog).
    private async void OnSaveReceivedClicked(object? sender, RoutedEventArgs e)
    {
        var entry = (TransferHistoryEntry)((Button)sender!).Tag!;
        if (entry.ItemPaths.Count == 0) return;

        var topLevel = GetTopLevel(this)!;
        try
        {
            if (entry.ItemPaths.Count == 1 && !Directory.Exists(entry.ItemPaths[0]))
            {
                var path = entry.ItemPaths[0];
                var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Save As",
                    SuggestedFileName = Path.GetFileName(path),
                });
                if (file == null) return;
                File.Copy(path, file.Path.LocalPath, overwrite: true);
            }
            else
            {
                var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Save To",
                });
                if (folders.Count == 0) return;
                var destRoot = folders[0].Path.LocalPath;

                foreach (var path in entry.ItemPaths)
                {
                    var dest = Path.Combine(destRoot, Path.GetFileName(path));
                    if (Directory.Exists(path)) CopyDirectory(path, dest);
                    else File.Copy(path, dest, overwrite: true);
                }
            }
        }
        catch (Exception ex)
        {
            ShowError($"Couldn't save that: {ex.Message}", "Couldn't save");
        }
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
        }
    }

    private async void OnSendFilesClicked(object? sender, RoutedEventArgs e)
    {
        var peer = (Peer)((Button)sender!).Tag!;
        ClosePeerFlyout();
        var topLevel = GetTopLevel(this)!;
        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Send Files",
            AllowMultiple = true,
        });
        if (files.Count == 0) return;
        await SendFilesAsync(files.Select(f => f.Path.LocalPath).ToList(), peer);
    }

    private async void OnSendFolderClicked(object? sender, RoutedEventArgs e)
    {
        var peer = (Peer)((Button)sender!).Tag!;
        ClosePeerFlyout();
        var topLevel = GetTopLevel(this)!;
        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Send Folder",
            AllowMultiple = false,
        });
        if (folders.Count == 0) return;
        await SendFolderAsync(folders[0].Path.LocalPath, peer);
    }

    /// Bypasses the system file picker (matches iOS/Android's debug hook) so
    /// discovery + transfer can be exercised end-to-end without manual
    /// interaction — this app has no headless UI test harness on Windows
    /// either, so the same pattern applies here.
    private void OnSendTestFileClicked(object? sender, RoutedEventArgs e)
    {
        var peer = (Peer)((Button)sender!).Tag!;
        ClosePeerFlyout();
        var path = Path.Combine(Path.GetTempPath(), $"filehustle-test-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.txt");
        File.WriteAllText(path, $"Hello from FileHustle debug test, sent at {DateTime.Now}.");
        _ = SendFilesAsync(new List<string> { path }, peer);
    }

    private Task SendFilesAsync(List<string> paths, Peer peer) =>
        SendItemsAsync(paths.Select(p => new SendableItem { Path = p, IsFolder = false }).ToList(), peer);

    private Task SendFolderAsync(string path, Peer peer) =>
        SendItemsAsync(new List<SendableItem> { new() { Path = path, IsFolder = true } }, peer);

    private async Task SendItemsAsync(List<SendableItem> items, Peer peer)
    {
        var name = peer.DisplayName;
        var isFolder = items.Any(i => i.IsFolder);

        // Progress<T> captures the UI SynchronizationContext here, so these
        // callbacks already run on the UI thread — but they're posted, so a
        // last report can land after SendAsync returns; `finished` keeps it
        // from overwriting the ✓ state.
        var finished = false;
        var progress = new Progress<TransferClient.SendProgress>(p =>
        {
            if (finished) return;
            switch (p.Phase)
            {
                case TransferClient.SendPhase.Preparing:
                    SendingCard.ShowIndeterminate($"Sending to {name}", isFolder ? "Preparing folder…" : "Preparing…");
                    break;
                case TransferClient.SendPhase.WaitingForAccept:
                    SendingCard.ShowIndeterminate($"Sending to {name}", $"Waiting for {name} to accept…");
                    break;
                case TransferClient.SendPhase.Sending:
                    SendingCard.ShowProgress($"Sending to {name}", p.BytesSent, p.TotalBytes);
                    break;
            }
        });

        SendingCard.ShowIndeterminate($"Sending to {name}", "Preparing…");
        SendingOverlay.IsVisible = true;
        try
        {
            await TransferClient.SendAsync(items, peer, progress);
            finished = true;
            SendingCard.ShowDone($"Sent to {name}", "");
            await Task.Delay(1200);
        }
        catch (Exception ex)
        {
            finished = true;
            SendingOverlay.IsVisible = false;
            ShowError(DescribeSendError(ex, name));
        }
        finally
        {
            SendingOverlay.IsVisible = false;
            SendingCard.Reset();
        }
    }

    private static string DescribeSendError(Exception ex, string peerName) => ex switch
    {
        TransferClient.DeclinedException => $"{peerName} declined the transfer.",
        TransferClient.TimedOutException => $"{peerName} didn't respond in time.",
        _ => ex.Message,
    };

    private void ShowError(string message, string title = "Couldn't send files")
    {
        ErrorTitleText.Text = title;
        ErrorText.Text = message;
        ErrorOverlay.IsVisible = true;
    }
}
