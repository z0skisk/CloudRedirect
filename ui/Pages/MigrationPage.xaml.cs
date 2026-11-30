using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CloudRedirect.Resources;
using CloudRedirect.Services;

namespace CloudRedirect.Pages;

public partial class MigrationPage : Page
{
    private static readonly (string Key, string Label)[] Providers =
    {
        ("gdrive", "Google Drive"),
        ("onedrive", "OneDrive"),
        ("r2", "Cloudflare R2"),
        ("s3", "S3 Compatible"),
        ("folder", "Folder / Local"),
    };

    private readonly SteamStoreClient _storeClient = SteamStoreClient.Shared;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _dstInfoCts;
    private CancellationTokenSource? _targetAuthCts;
    private OAuthService? _targetOAuth;
    private Process? _cliProcess;

    private bool _initializing;
    private bool _loadingStagingFields;
    private bool _isScanning;
    private bool _isTargetAuthRunning;
    private bool _isVerifyingTarget;

    private string? _activeProvider; // provider currently written in config.json
    private List<MigrationAppInfo>? _sourceApps;

    // Source & destination resolved account identities (from CLI `account-info`).
    private string? _srcAccountId;
    private string? _srcAccountLabel;
    private string? _dstAccountId;
    private string? _dstAccountLabel;
    private bool _dstTargetVerified;

    // Captured parameters of the last migration run (for Retry / manual Switch).
    private MigrationResult? _lastResult;
    private string? _lastSrc;
    private string? _lastDst;
    private string? _lastSrcTokenPath;
    private string? _lastDstTokenPath;
    private string? _lastSrcLabel;
    private string? _lastDstLabel;
    private bool _lastWasSameProvider;

    public MigrationPage()
    {
        InitializeComponent();
        Loaded += MigrationPage_Loaded;
        Unloaded += MigrationPage_Unloaded;
    }

    // ── Initialization ──────────────────────────────────────────────────

    private void MigrationPage_Loaded(object sender, RoutedEventArgs e)
    {
        _initializing = true;
        try
        {
            SourceCombo.Items.Clear();
            DestCombo.Items.Clear();
            foreach (var (key, label) in Providers)
            {
                SourceCombo.Items.Add(new ComboBoxItem { Content = label, Tag = key });
                DestCombo.Items.Add(new ComboBoxItem { Content = label, Tag = key });
            }

            // Pre-select source to current configured provider.
            var config = SteamDetector.ReadConfig();
            _activeProvider = config?.Provider;
            int srcIdx = 0;
            if (config != null)
            {
                string effective = config.Provider == "local" ? "folder" : config.Provider;
                for (int i = 0; i < Providers.Length; i++)
                {
                    if (Providers[i].Key == effective)
                    {
                        srcIdx = i;
                        break;
                    }
                }
                if (!string.IsNullOrEmpty(config.SyncPath))
                    SourceFolderBox.Text = config.SyncPath;
            }

            SourceCombo.SelectedIndex = srcIdx;
            DestCombo.SelectedIndex = srcIdx == 0 ? 1 : 0;

            RefreshActiveProviderBanner();
        }
        finally
        {
            _initializing = false;
        }

        ValidateAndScan();
    }

    private void MigrationPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
        _dstInfoCts?.Cancel();
        _targetAuthCts?.Cancel();
    }

    // Shows which provider the app is currently reading/writing saves through.
    private void RefreshActiveProviderBanner()
    {
        if (ActiveProviderText == null) return;
        if (string.IsNullOrEmpty(_activeProvider))
        {
            ActiveProviderBar.Visibility = Visibility.Collapsed;
            return;
        }
        ActiveProviderBar.Visibility = Visibility.Visible;
        ActiveProviderText.Text = GetProviderLabel(_activeProvider);
    }

    // ── Validation, Target Setup & Source Scanning ──────────────────────

    private string? SelectedSourceKey => (SourceCombo?.SelectedItem as ComboBoxItem)?.Tag as string;
    private string? SelectedDestKey => (DestCombo?.SelectedItem as ComboBoxItem)?.Tag as string;

    private void Provider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        CancelTargetOAuth();
        ValidateAndScan();
    }

    private void FolderBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        if (SelectedSourceKey == "folder")
            ValidateAndScan();
    }

    private void DestFolderBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_initializing) return;
        if (SelectedDestKey == "folder")
        {
            UpdateFolderDestState();
            UpdateStartButtonState();
        }
    }

    private void BrowseSourceFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = S.Get("Migration_SourceFolder"),
            Multiselect = false,
        };
        if (!string.IsNullOrEmpty(SourceFolderBox.Text) && Directory.Exists(SourceFolderBox.Text))
            dialog.InitialDirectory = SourceFolderBox.Text;
        if (dialog.ShowDialog() == true)
        {
            SourceFolderBox.Text = dialog.FolderName;
            ValidateAndScan();
        }
    }

    private void BrowseDestFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = S.Get("Migration_DestFolder"),
            Multiselect = false,
        };
        if (!string.IsNullOrEmpty(DestFolderBox.Text) && Directory.Exists(DestFolderBox.Text))
            dialog.InitialDirectory = DestFolderBox.Text;
        if (dialog.ShowDialog() == true)
        {
            DestFolderBox.Text = dialog.FolderName;
            UpdateFolderDestState();
            UpdateStartButtonState();
        }
    }

    private void DestS3BrowseCaCert_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select CA Certificate",
            Filter = "PEM files (*.pem)|*.pem|Certificate files (*.crt;*.cer)|*.crt;*.cer|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (!string.IsNullOrEmpty(DestS3CaCertBox.Text) && File.Exists(DestS3CaCertBox.Text))
            dialog.InitialDirectory = Path.GetDirectoryName(DestS3CaCertBox.Text);
        if (dialog.ShowDialog() == true)
            DestS3CaCertBox.Text = dialog.FileName;
    }

    private void DestCredField_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing || _loadingStagingFields) return;
        if (SelectedSourceKey == SelectedDestKey && SelectedDestKey is "r2" or "s3")
        {
            _dstTargetVerified = false;
            _dstAccountId = null;
            _dstAccountLabel = null;
            SetAccountText(DestAccountText, null);
            SetDestTargetStatus(S.Get("Migration_NeedTargetAccount"), isError: false);
            UpdateStartButtonState();
        }
    }

    private void ValidateAndScan()
    {
        if (SourceCombo == null || DestCombo == null || StartButton == null)
            return;

        _dstInfoCts?.Cancel();
        _isVerifyingTarget = false;

        string? src = SelectedSourceKey;
        string? dst = SelectedDestKey;

        _srcAccountId = null;
        _srcAccountLabel = null;
        _dstAccountId = null;
        _dstAccountLabel = null;
        _dstTargetVerified = false;
        SetAccountText(SourceAccountText, null);
        SetAccountText(DestAccountText, null);
        SetDestTargetStatus(null, isError: false);

        if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(dst))
        {
            StartButton.IsEnabled = false;
            SetValidation("", isError: false);
            HideSourceApps();
            SourceFolderBorder.Visibility = Visibility.Collapsed;
            DestTargetBorder.Visibility = Visibility.Collapsed;
            return;
        }

        bool isSameProvider = src == dst;
        bool srcIsFolder = src == "folder";
        bool dstIsFolder = dst == "folder";

        // Toggle source folder picker.
        SourceFolderBorder.Visibility = srcIsFolder ? Visibility.Visible : Visibility.Collapsed;

        // Toggle destination target panel (shown for same-provider or folder destination).
        bool showDestPanel = isSameProvider || dstIsFolder;
        DestTargetBorder.Visibility = showDestPanel ? Visibility.Visible : Visibility.Collapsed;
        DestFolderPanel.Visibility = dstIsFolder ? Visibility.Visible : Visibility.Collapsed;
        DestOAuthPanel.Visibility = (isSameProvider && dst is "gdrive" or "onedrive")
            ? Visibility.Visible : Visibility.Collapsed;
        DestR2Panel.Visibility = (isSameProvider && dst == "r2")
            ? Visibility.Visible : Visibility.Collapsed;
        DestS3Panel.Visibility = (isSameProvider && dst == "s3")
            ? Visibility.Visible : Visibility.Collapsed;

        DestTargetHeader.Text = dstIsFolder
            ? S.Get("Migration_DestFolder")
            : S.Get("Migration_TargetAccountTitle");

        SetValidation("", isError: false);

        // Configure destination state.
        if (dstIsFolder)
        {
            UpdateFolderDestState();
        }
        else if (isSameProvider && dst is "gdrive" or "onedrive")
        {
            DestSignInButton.Content = S.Get("Migration_SignInTarget");
            DestOAuthStatusText.Text = S.Get("Migration_NeedTargetAccount");
            var stagingPath = GetStagingPath(dst);
            if (!string.IsNullOrEmpty(stagingPath) && File.Exists(stagingPath))
            {
                VerifyDestinationAccountAsync(dst, stagingPath, isSameProvider: true);
            }
        }
        else if (isSameProvider && dst == "r2")
        {
            var stagingPath = GetStagingPath("r2");
            LoadR2StagingFields(stagingPath);
            if (!string.IsNullOrEmpty(stagingPath) && File.Exists(stagingPath))
            {
                VerifyDestinationAccountAsync("r2", stagingPath, isSameProvider: true);
            }
        }
        else if (isSameProvider && dst == "s3")
        {
            var stagingPath = GetStagingPath("s3");
            LoadS3StagingFields(stagingPath);
            if (!string.IsNullOrEmpty(stagingPath) && File.Exists(stagingPath))
            {
                VerifyDestinationAccountAsync("s3", stagingPath, isSameProvider: true);
            }
        }
        else
        {
            // Cross-provider cloud migration: destination uses its configured credentials.
            _dstTargetVerified = true;
            var dstToken = ResolveTokenPath(dst);
            if (!string.IsNullOrEmpty(dstToken) && File.Exists(dstToken))
            {
                VerifyDestinationAccountAsync(dst, dstToken, isSameProvider: false);
            }
        }

        // Source scan.
        if (srcIsFolder)
        {
            string folderPath = SourceFolderBox.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(folderPath))
            {
                HideSourceApps();
                SetValidation(S.Get("Migration_NeedSourceFolder"), isError: false);
                UpdateStartButtonState();
                return;
            }
            ScanSourceProvider(src, folderPath);
        }
        else
        {
            ScanSourceProvider(src, ResolveTokenPath(src));
        }

        UpdateStartButtonState();
    }

    private void UpdateFolderDestState()
    {
        string dstPath = DestFolderBox.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(dstPath))
        {
            _dstAccountId = null;
            _dstAccountLabel = null;
            _dstTargetVerified = false;
            SetAccountText(DestAccountText, null);
            SetDestTargetStatus(S.Get("Migration_NeedDestFolder"), isError: false);
            return;
        }

        string normDst = NormalizeFolderCompare(dstPath);
        _dstAccountId = "folder:" + normDst;
        _dstAccountLabel = dstPath;
        SetAccountText(DestAccountText, dstPath);

        if (SelectedSourceKey == "folder")
        {
            string srcPath = SourceFolderBox.Text?.Trim() ?? "";
            if (!string.IsNullOrEmpty(srcPath) && NormalizeFolderCompare(srcPath) == normDst)
            {
                _dstTargetVerified = false;
                SetDestTargetStatus(S.Get("Migration_SameFolder"), isError: true);
                return;
            }
        }

        _dstTargetVerified = true;
        SetDestTargetStatus(S.Format("Migration_TargetReady", dstPath), isError: false);
    }

    private static string NormalizeFolderCompare(string path)
    {
        try
        {
            string full = Path.GetFullPath(path).Replace('\\', '/');
            while (full.Length > 1 && full.EndsWith('/'))
            {
                if (full.Length == 3 && full[1] == ':') break;
                full = full[..^1];
            }
            return full.ToLowerInvariant();
        }
        catch
        {
            return path.Trim().Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
        }
    }

    private void SetValidation(string text, bool isError)
    {
        ValidationText.Text = text;
        ValidationText.Foreground = isError
            ? new SolidColorBrush(Color.FromRgb(0xE0, 0x40, 0x40))
            : (Brush)FindResource("TextFillColorSecondaryBrush");
    }

    private void SetDestTargetStatus(string? text, bool isError)
    {
        if (string.IsNullOrEmpty(text))
        {
            DestTargetStatusText.Text = "";
            DestTargetStatusText.Visibility = Visibility.Collapsed;
            return;
        }
        DestTargetStatusText.Text = text;
        DestTargetStatusText.Visibility = Visibility.Visible;
        DestTargetStatusText.Foreground = isError
            ? new SolidColorBrush(Color.FromRgb(0xE0, 0x40, 0x40))
            : (Brush)FindResource("TextFillColorSecondaryBrush");
    }

    private static void SetAccountText(TextBlock block, string? label)
    {
        if (string.IsNullOrEmpty(label))
        {
            block.Text = "";
            block.Visibility = Visibility.Collapsed;
        }
        else
        {
            block.Text = label;
            block.Visibility = Visibility.Visible;
        }
    }

    private void UpdateStartButtonState()
    {
        if (StartButton == null) return;
        string? src = SelectedSourceKey;
        string? dst = SelectedDestKey;

        bool hasApps = !_isScanning && _sourceApps != null && _sourceApps.Count > 0;
        bool busy = _isTargetAuthRunning || _isVerifyingTarget;

        if (!hasApps || busy || string.IsNullOrEmpty(src) || string.IsNullOrEmpty(dst))
        {
            StartButton.IsEnabled = false;
            return;
        }

        bool sameAccount = !string.IsNullOrEmpty(_srcAccountId) &&
                           !string.IsNullOrEmpty(_dstAccountId) &&
                           string.Equals(_srcAccountId, _dstAccountId, StringComparison.Ordinal);
        if (sameAccount)
        {
            StartButton.IsEnabled = false;
            return;
        }

        if (dst == "folder")
        {
            StartButton.IsEnabled = _dstTargetVerified;
            return;
        }

        if (src == dst)
        {
            StartButton.IsEnabled = _dstTargetVerified &&
                                    !string.IsNullOrEmpty(_srcAccountId) &&
                                    !string.IsNullOrEmpty(_dstAccountId);
            return;
        }

        StartButton.IsEnabled = true;
    }

    private void ReevaluateSameAccountConflict()
    {
        string? src = SelectedSourceKey;
        string? dst = SelectedDestKey;
        if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(dst)) return;

        bool conflict = !string.IsNullOrEmpty(_srcAccountId) &&
                        !string.IsNullOrEmpty(_dstAccountId) &&
                        string.Equals(_srcAccountId, _dstAccountId, StringComparison.Ordinal);

        if (conflict)
        {
            string msg = (src == "folder" && dst == "folder")
                ? S.Get("Migration_SameFolder")
                : S.Get("Migration_SameAccount");
            if (src == dst)
                SetDestTargetStatus(msg, isError: true);
            else
                SetValidation(msg, isError: true);
        }
        else if (src == dst && _dstTargetVerified && !string.IsNullOrEmpty(_dstAccountLabel))
        {
            SetDestTargetStatus(S.Format("Migration_TargetReady", _dstAccountLabel), isError: false);
        }

        UpdateStartButtonState();
    }

    private void HideSourceApps()
    {
        _scanCts?.Cancel();
        _isScanning = false;
        ScanLoadingPanel.Visibility = Visibility.Collapsed;
        SourceAppsHeader.Visibility = Visibility.Collapsed;
        SourceAppList.Visibility = Visibility.Collapsed;
        _sourceApps = null;
    }

    private async void ScanSourceProvider(string provider, string? tokenPath)
    {
        _scanCts?.Cancel();
        _scanCts = new CancellationTokenSource();
        var token = _scanCts.Token;

        _isScanning = true;
        ScanLoadingPanel.Visibility = Visibility.Visible;
        SourceAppsHeader.Visibility = Visibility.Collapsed;
        SourceAppList.Visibility = Visibility.Collapsed;
        UpdateStartButtonState();

        // Fetch source account identity in parallel so the label appears promptly.
        var infoTask = Task.Run(() => FetchAccountInfo(provider, tokenPath, token), token);

        try
        {
            var apps = await Task.Run(() => FetchSourceApps(provider, tokenPath, token), token);
            if (token.IsCancellationRequested) return;

            var info = await infoTask;
            if (token.IsCancellationRequested) return;

            if (info.Ok)
            {
                _srcAccountId = info.AccountId;
                _srcAccountLabel = info.AccountLabel;
                SetAccountText(SourceAccountText, info.AccountLabel);
            }

            _sourceApps = apps;
            _isScanning = false;
            ScanLoadingPanel.Visibility = Visibility.Collapsed;

            if (apps.Count == 0)
            {
                SetValidation("No cloud data found on source provider.", isError: true);
                ReevaluateSameAccountConflict();
                return;
            }

            int accountCount = apps.Select(a => a.AccountId).Distinct().Count();
            string header = accountCount > 1
                ? $"{apps.Count} game(s) across {accountCount} accounts on {GetProviderLabel(provider)}:"
                : $"{apps.Count} game(s) on {GetProviderLabel(provider)}:";
            SourceAppsHeader.Text = header;
            SourceAppsHeader.Visibility = Visibility.Visible;
            SourceAppList.ItemsSource = apps;
            SourceAppList.Visibility = Visibility.Visible;

            ReevaluateSameAccountConflict();
            _ = ResolveGameNamesAsync(apps, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                _isScanning = false;
                ScanLoadingPanel.Visibility = Visibility.Collapsed;
                SetValidation($"Scan failed: {ex.Message}", isError: true);
                UpdateStartButtonState();
            }
        }
    }

    private async void VerifyDestinationAccountAsync(string provider, string tokenPath, bool isSameProvider)
    {
        _dstInfoCts?.Cancel();
        _dstInfoCts = new CancellationTokenSource();
        var token = _dstInfoCts.Token;

        if (isSameProvider)
        {
            _isVerifyingTarget = true;
            SetDestTargetStatus(S.Get("Migration_VerifyingTarget"), isError: false);
            UpdateStartButtonState();
        }

        try
        {
            var info = await Task.Run(() => FetchAccountInfo(provider, tokenPath, token), token);
            if (token.IsCancellationRequested) return;

            if (info.Ok)
            {
                _dstAccountId = info.AccountId;
                _dstAccountLabel = info.AccountLabel;
                SetAccountText(DestAccountText, info.AccountLabel);

                if (isSameProvider)
                {
                    _dstTargetVerified = true;
                    if (provider is "gdrive" or "onedrive")
                    {
                        DestSignInButton.Content = S.Get("Migration_ChangeAccount");
                        DestOAuthStatusText.Text = S.Format("Migration_TargetReady", info.AccountLabel);
                    }
                }
            }
            else if (isSameProvider)
            {
                _dstAccountId = null;
                _dstAccountLabel = null;
                _dstTargetVerified = false;
                SetDestTargetStatus(info.Error, isError: true);
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && isSameProvider)
            {
                _dstTargetVerified = false;
                SetDestTargetStatus(ex.Message, isError: true);
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _isVerifyingTarget = false;
                ReevaluateSameAccountConflict();
            }
        }
    }

    // ── Destination Target Auth (Same-Provider OAuth / R2 / S3) ─────────

    private async void DestSignIn_Click(object sender, RoutedEventArgs e)
    {
        if (_isTargetAuthRunning) return;
        string? provider = SelectedDestKey;
        if (provider is not "gdrive" and not "onedrive") return;

        string stagingPath = GetStagingPath(provider);
        _isTargetAuthRunning = true;
        _targetAuthCts = new CancellationTokenSource();
        _targetOAuth = new OAuthService();

        DestSignInButton.IsEnabled = false;
        DestCancelAuthButton.Visibility = Visibility.Visible;
        SourceCombo.IsEnabled = false;
        DestCombo.IsEnabled = false;
        DestOAuthStatusText.Text = S.Get("Migration_WaitingForBrowser");
        SetDestTargetStatus(null, isError: false);
        UpdateStartButtonState();

        bool ok = false;
        try
        {
            ok = await _targetOAuth.AuthorizeAsync(
                provider,
                stagingPath,
                msg => Dispatcher.BeginInvoke(() => DestOAuthStatusText.Text = msg),
                _targetAuthCts.Token,
                selectAccount: true);
        }
        catch (OperationCanceledException)
        {
            DestOAuthStatusText.Text = S.Get("Migration_NeedTargetAccount");
        }
        catch (Exception ex)
        {
            SetDestTargetStatus(ex.Message, isError: true);
        }
        finally
        {
            _targetOAuth?.Dispose();
            _targetOAuth = null;
            _targetAuthCts?.Dispose();
            _targetAuthCts = null;
            _isTargetAuthRunning = false;

            DestSignInButton.IsEnabled = true;
            DestCancelAuthButton.Visibility = Visibility.Collapsed;
            SourceCombo.IsEnabled = true;
            DestCombo.IsEnabled = true;
            UpdateStartButtonState();
        }

        if (ok)
        {
            VerifyDestinationAccountAsync(provider, stagingPath, isSameProvider: true);
        }
    }

    private void DestCancelAuth_Click(object sender, RoutedEventArgs e)
    {
        CancelTargetOAuth();
    }

    private void CancelTargetOAuth()
    {
        try { _targetAuthCts?.Cancel(); } catch { }
    }

    private async void DestR2SaveVerify_Click(object sender, RoutedEventArgs e)
    {
        var accountId = DestR2AccountIdBox.Text?.Trim() ?? "";
        var accessKey = DestR2AccessKeyBox.Text?.Trim() ?? "";
        var secretKey = DestR2SecretKeyBox.Password?.Trim() ?? "";
        var bucket = DestR2BucketBox.Text?.Trim() ?? "";
        var keyPrefix = DestR2KeyPrefixBox.Text?.Trim() ?? "";
        var endpoint = DestR2EndpointBox.Text?.Trim() ?? "";

        if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(accessKey) ||
            string.IsNullOrEmpty(secretKey) || string.IsNullOrEmpty(bucket))
        {
            await Dialog.ShowWarningAsync(S.Get("CloudProvider_R2CredTitle"),
                S.Get("CloudProvider_R2FieldsRequired"));
            return;
        }

        string stagingPath = GetStagingPath("r2");
        string tempPath = stagingPath + ".verify.tmp";
        var cred = new Dictionary<string, string>
        {
            ["account_id"] = accountId,
            ["access_key_id"] = accessKey,
            ["secret_access_key"] = secretKey,
            ["bucket"] = bucket,
        };
        if (!string.IsNullOrEmpty(keyPrefix)) cred["key_prefix"] = keyPrefix;
        if (!string.IsNullOrEmpty(endpoint)) cred["endpoint"] = endpoint;

        var json = JsonSerializer.Serialize(cred, new JsonSerializerOptions { WriteIndented = true });
        TokenFile.WriteJson(tempPath, json);

        await VerifyS3CompatibleTargetAsync("r2", tempPath, stagingPath, DestR2SaveVerifyButton);
    }

    private async void DestS3SaveVerify_Click(object sender, RoutedEventArgs e)
    {
        var endpoint = DestS3EndpointBox.Text?.Trim() ?? "";
        var accessKey = DestS3AccessKeyBox.Text?.Trim() ?? "";
        var secretKey = DestS3SecretKeyBox.Password?.Trim() ?? "";
        var bucket = DestS3BucketBox.Text?.Trim() ?? "";
        var region = DestS3RegionBox.Text?.Trim() ?? "";
        var keyPrefix = DestS3KeyPrefixBox.Text?.Trim() ?? "";
        var caCertPath = DestS3CaCertBox.Text?.Trim() ?? "";

        if (string.IsNullOrEmpty(accessKey) || string.IsNullOrEmpty(secretKey) ||
            string.IsNullOrEmpty(bucket) || string.IsNullOrEmpty(endpoint) ||
            string.IsNullOrEmpty(region))
        {
            await Dialog.ShowWarningAsync(S.Get("CloudProvider_S3CredTitle"),
                S.Get("CloudProvider_S3FieldsRequired"));
            return;
        }

        string stagingPath = GetStagingPath("s3");
        string tempPath = stagingPath + ".verify.tmp";
        var cred = new JsonObject
        {
            ["access_key_id"] = accessKey,
            ["secret_access_key"] = secretKey,
            ["bucket"] = bucket,
            ["endpoint"] = endpoint,
            ["region"] = region,
        };
        if (!string.IsNullOrEmpty(keyPrefix)) cred["key_prefix"] = keyPrefix;
        if (DestS3SignPayloadCheck.IsChecked == true) cred["sign_payload"] = true;
        if (DestS3InsecureHttpCheck.IsChecked == true) cred["allow_insecure_http"] = true;
        if (DestS3InsecureTlsCheck.IsChecked == true) cred["allow_insecure_tls"] = true;
        if (!string.IsNullOrEmpty(caCertPath)) cred["ca_cert_path"] = caCertPath;

        var json = cred.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        TokenFile.WriteJson(tempPath, json);

        await VerifyS3CompatibleTargetAsync("s3", tempPath, stagingPath, DestS3SaveVerifyButton);
    }

    private async Task VerifyS3CompatibleTargetAsync(
        string provider, string tempPath, string stagingPath, Wpf.Ui.Controls.Button button)
    {
        _dstInfoCts?.Cancel();
        var myCts = new CancellationTokenSource();
        _dstInfoCts = myCts;
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(myCts.Token, timeoutCts.Token);
        var token = linked.Token;

        _isVerifyingTarget = true;
        _dstTargetVerified = false;
        button.IsEnabled = false;
        SetDestTargetStatus(S.Get("Migration_VerifyingTarget"), isError: false);
        UpdateStartButtonState();

        try
        {
            var info = await Task.Run(() => FetchAccountInfo(provider, tempPath, token), token);
            if (myCts.IsCancellationRequested) return;
            if (!info.Ok)
            {
                SetDestTargetStatus(info.Error ?? "Failed to read destination credentials", isError: true);
                return;
            }

            if (!string.IsNullOrEmpty(_srcAccountId) &&
                string.Equals(_srcAccountId, info.AccountId, StringComparison.Ordinal))
            {
                _dstAccountId = info.AccountId;
                _dstAccountLabel = info.AccountLabel;
                SetAccountText(DestAccountText, info.AccountLabel);
                SetDestTargetStatus(S.Get("Migration_SameAccount"), isError: true);
                return;
            }

            // Real bucket connectivity probe using the temporary credentials file.
            var (connOk, connErr) = await Task.Run(() => TestTargetConnection(provider, tempPath, token), token);
            if (myCts.IsCancellationRequested) return;
            if (!connOk)
            {
                SetDestTargetStatus(S.Format("CloudProvider_TestFailed", connErr ?? "Connection failed"), isError: true);
                return;
            }

            // Only promote verified credentials into stagingPath after probe succeeds.
            FileUtils.AtomicWriteAllBytes(stagingPath, File.ReadAllBytes(tempPath));
            _dstAccountId = info.AccountId;
            _dstAccountLabel = info.AccountLabel;
            SetAccountText(DestAccountText, info.AccountLabel);
            _dstTargetVerified = true;
            SetDestTargetStatus(S.Format("Migration_TargetReady", info.AccountLabel), isError: false);
        }
        catch (OperationCanceledException)
        {
            if (myCts.IsCancellationRequested) return;
            SetDestTargetStatus("Verification timed out.", isError: true);
        }
        catch (Exception ex)
        {
            if (!myCts.IsCancellationRequested)
                SetDestTargetStatus(ex.Message, isError: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            button.IsEnabled = true;
            if (_dstInfoCts == myCts)
            {
                _isVerifyingTarget = false;
                ReevaluateSameAccountConflict();
            }
        }
    }

    private void LoadR2StagingFields(string path)
    {
        _loadingStagingFields = true;
        try
        {
            DestR2AccountIdBox.Text = "";
            DestR2AccessKeyBox.Text = "";
            DestR2SecretKeyBox.Password = "";
            DestR2BucketBox.Text = "";
            DestR2KeyPrefixBox.Text = "";
            DestR2EndpointBox.Text = "";

            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            var json = TokenFile.ReadJson(path);
            if (string.IsNullOrEmpty(json)) return;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("account_id", out var a)) DestR2AccountIdBox.Text = a.GetString() ?? "";
            if (root.TryGetProperty("access_key_id", out var ak)) DestR2AccessKeyBox.Text = ak.GetString() ?? "";
            if (root.TryGetProperty("secret_access_key", out var sk)) DestR2SecretKeyBox.Password = sk.GetString() ?? "";
            if (root.TryGetProperty("bucket", out var b)) DestR2BucketBox.Text = b.GetString() ?? "";
            if (root.TryGetProperty("key_prefix", out var kp)) DestR2KeyPrefixBox.Text = kp.GetString() ?? "";
            if (root.TryGetProperty("endpoint", out var ep)) DestR2EndpointBox.Text = ep.GetString() ?? "";
        }
        catch { }
        finally { _loadingStagingFields = false; }
    }

    private void LoadS3StagingFields(string path)
    {
        _loadingStagingFields = true;
        try
        {
            DestS3EndpointBox.Text = "";
            DestS3AccessKeyBox.Text = "";
            DestS3SecretKeyBox.Password = "";
            DestS3BucketBox.Text = "";
            DestS3RegionBox.Text = "";
            DestS3KeyPrefixBox.Text = "";
            DestS3CaCertBox.Text = "";
            DestS3SignPayloadCheck.IsChecked = false;
            DestS3InsecureHttpCheck.IsChecked = false;
            DestS3InsecureTlsCheck.IsChecked = false;

            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            var json = TokenFile.ReadJson(path);
            if (string.IsNullOrEmpty(json)) return;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("endpoint", out var ep)) DestS3EndpointBox.Text = ep.GetString() ?? "";
            if (root.TryGetProperty("access_key_id", out var ak)) DestS3AccessKeyBox.Text = ak.GetString() ?? "";
            if (root.TryGetProperty("secret_access_key", out var sk)) DestS3SecretKeyBox.Password = sk.GetString() ?? "";
            if (root.TryGetProperty("bucket", out var b)) DestS3BucketBox.Text = b.GetString() ?? "";
            if (root.TryGetProperty("region", out var r)) DestS3RegionBox.Text = r.GetString() ?? "";
            if (root.TryGetProperty("key_prefix", out var kp)) DestS3KeyPrefixBox.Text = kp.GetString() ?? "";
            if (root.TryGetProperty("ca_cert_path", out var ca)) DestS3CaCertBox.Text = ca.GetString() ?? "";
            DestS3SignPayloadCheck.IsChecked = root.TryGetProperty("sign_payload", out var sp) && sp.ValueKind == JsonValueKind.True;
            DestS3InsecureHttpCheck.IsChecked = root.TryGetProperty("allow_insecure_http", out var ih) && ih.ValueKind == JsonValueKind.True;
            DestS3InsecureTlsCheck.IsChecked = root.TryGetProperty("allow_insecure_tls", out var it) && it.ValueKind == JsonValueKind.True;
        }
        catch { }
        finally { _loadingStagingFields = false; }
    }

    // ── CLI helpers ─────────────────────────────────────────────────────

    private static (int ExitCode, string Stdout, string Stderr) RunCliCommand(
        IEnumerable<string> args, CancellationToken cancel)
    {
        string? cliPath = EmbeddedCli.EnsureExtracted();
        if (string.IsNullOrEmpty(cliPath) || !File.Exists(cliPath))
            throw new InvalidOperationException("CLI not available");

        var psi = new ProcessStartInfo
        {
            FileName = cliPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        process.Start();
        using var reg = cancel.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); } catch { }
        });

        var stderrTask = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        string stderr = stderrTask.GetAwaiter().GetResult();
        cancel.ThrowIfCancellationRequested();

        return (process.ExitCode, output, stderr);
    }

    private static string ExtractLastJsonObject(string text)
    {
        // CLI prints its JSON response on a single line (potentially after log lines).
        // Never use LastIndexOf('{') — nested objects like {"apps":[{...}]} would slice inside the array.
        string[] lines = text.Split('\n');
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string line = lines[i].Trim();
            if (line.StartsWith('{'))
                return line;
        }
        return text.Trim();
    }

    private sealed record AccountInfoResult(bool Ok, string? AccountId, string? AccountLabel, string? Error);

    private static AccountInfoResult FetchAccountInfo(string provider, string? tokenPath, CancellationToken cancel)
    {
        try
        {
            var args = new List<string> { "account-info", provider };
            if (!string.IsNullOrEmpty(tokenPath))
            {
                args.Add("--token");
                args.Add(tokenPath);
            }
            var (exitCode, output, _) = RunCliCommand(args, cancel);
            string json = ExtractLastJsonObject(output);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (exitCode == 0 && root.TryGetProperty("success", out var okProp) && okProp.ValueKind == JsonValueKind.True)
            {
                string id = root.TryGetProperty("account_id", out var idp) ? idp.GetString() ?? "" : "";
                string label = root.TryGetProperty("account_label", out var lp) ? lp.GetString() ?? "" : "";
                return new AccountInfoResult(!string.IsNullOrEmpty(id), id, label, null);
            }
            string err = root.TryGetProperty("error", out var ep) ? ep.GetString() ?? "Unknown error" : "Failed to get account info";
            return new AccountInfoResult(false, null, null, err);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new AccountInfoResult(false, null, null, ex.Message);
        }
    }

    private static (bool Ok, string? Error) TestTargetConnection(string provider, string tokenPath, CancellationToken cancel)
    {
        try
        {
            var args = new List<string> { "list-remote-app-ids", provider, "0", "--token", tokenPath };
            var (exitCode, output, _) = RunCliCommand(args, cancel);
            string json = ExtractLastJsonObject(output);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (exitCode == 0 && root.TryGetProperty("success", out var okProp) && okProp.ValueKind == JsonValueKind.True)
                return (true, null);
            string err = root.TryGetProperty("error", out var ep) ? ep.GetString() ?? "Connection test failed" : "Connection test failed";
            return (false, err);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Uses `scan-all` CLI command: shallow ListSubfolders per account.
    /// Only returns app IDs — no file counting (that happens during migration).
    /// </summary>
    private List<MigrationAppInfo> FetchSourceApps(string provider, string? tokenPath, CancellationToken cancel)
    {
        var args = new List<string> { "scan-all", provider };
        if (!string.IsNullOrEmpty(tokenPath))
        {
            args.Add("--token");
            args.Add(tokenPath);
        }

        var (exitCode, output, _) = RunCliCommand(args, cancel);
        string json = ExtractLastJsonObject(output);

        if (exitCode != 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("error", out var ep))
                    throw new InvalidOperationException(ep.GetString() ?? "Unknown error");
            }
            catch (JsonException) { }
            throw new InvalidOperationException($"CLI exited with code {exitCode}");
        }

        var apps = new List<MigrationAppInfo>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("apps", out var appsArr) && appsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in appsArr.EnumerateArray())
                {
                    var appId = item.TryGetProperty("app_id", out var aid) ? aid.GetString() ?? "" : "";
                    var accountId = item.TryGetProperty("account_id", out var acId) ? acId.GetString() ?? "" : "";

                    if (!string.IsNullOrEmpty(appId) && appId != "0")
                    {
                        apps.Add(new MigrationAppInfo
                        {
                            AppId = appId,
                            AccountId = accountId,
                        });
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid CLI response: {ex.Message}");
        }

        return apps;
    }

    private async Task ResolveGameNamesAsync(List<MigrationAppInfo> apps, CancellationToken cancel)
    {
        try
        {
            var appIds = apps
                .Select(a => uint.TryParse(a.AppId, out var id) ? id : 0)
                .Where(id => id != 0)
                .Distinct()
                .ToList();

            if (appIds.Count == 0) return;

            var storeInfo = await _storeClient.GetAppInfoAsync(appIds);
            cancel.ThrowIfCancellationRequested();

            foreach (var app in apps)
            {
                if (uint.TryParse(app.AppId, out var id) && storeInfo.TryGetValue(id, out var info))
                {
                    app.Name = info.Name;
                    app.HeaderUrl = info.HeaderUrl;
                }
            }
        }
        catch { /* Store lookup failure is non-fatal */ }
    }

    // ── Paths & Pre-flight auth check ───────────────────────────────────

    private static string GetAppDataDir()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "CloudRedirect");
    }

    private static string GetStagingPath(string provider)
    {
        string fileName = provider switch
        {
            "gdrive"   => "migration_dst_google_tokens.json",
            "onedrive" => "migration_dst_onedrive_tokens.json",
            "r2"       => "migration_dst_r2_credentials.json",
            "s3"       => "migration_dst_s3_credentials.json",
            _          => $"migration_dst_{provider}_tokens.json",
        };
        return Path.Combine(GetAppDataDir(), fileName);
    }

    private static string? ResolveTokenPath(string provider)
    {
        if (provider == "folder")
            return SteamDetector.ReadConfig()?.SyncPath;

        var configDir = SteamDetector.GetConfigDir();
        if (string.IsNullOrEmpty(configDir)) return null;

        var configPath = Path.Combine(configDir, "config.json");
        if (File.Exists(configPath))
        {
            try
            {
                var json = File.ReadAllText(configPath);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                // 1) Per-provider registry (survives provider switches).
                if (root.TryGetProperty("token_paths", out var tps) &&
                    tps.ValueKind == JsonValueKind.Object &&
                    tps.TryGetProperty(provider, out var perProv))
                {
                    var path = perProv.GetString();
                    if (!string.IsNullOrEmpty(path)) return path;
                }

                // 2) Active provider's token_path.
                if (root.TryGetProperty("provider", out var pp) && pp.GetString() == provider &&
                    root.TryGetProperty("token_path", out var tp))
                {
                    var path = tp.GetString();
                    if (!string.IsNullOrEmpty(path)) return path;
                }
            }
            catch { }
        }

        // 3) Convention-based fallback matching CloudProviderPage defaults.
        var fileName = provider switch
        {
            "gdrive"   => "google_tokens.json",
            "onedrive" => "onedrive_tokens.json",
            "r2"       => "r2_credentials.json",
            "s3"       => "s3_credentials.json",
            _          => $"{provider}_tokens.json",
        };
        return Path.Combine(GetAppDataDir(), fileName);
    }

    private static (bool Ok, string Message) CheckProviderAuth(string provider, string? tokenPath, bool isDestination)
    {
        if (provider == "folder")
        {
            if (string.IsNullOrWhiteSpace(tokenPath))
                return (false, "Folder path is empty");
            if (!isDestination && !Directory.Exists(tokenPath))
                return (false, $"Source folder not found: {tokenPath}");
            return (true, "Folder ready");
        }

        if (string.IsNullOrEmpty(tokenPath))
            return (false, "Cannot determine credential path");

        if (!File.Exists(tokenPath))
            return (false, $"Credential file not found.\nExpected: {tokenPath}");

        try
        {
            var fi = new FileInfo(tokenPath);
            if (fi.Length == 0)
                return (false, $"Credential file is empty: {Path.GetFileName(tokenPath)}");
        }
        catch (Exception ex)
        {
            return (false, $"Cannot read credential file: {ex.Message}");
        }

        return (true, "Credentials found");
    }

    // ── Start Migration ─────────────────────────────────────────────────

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        string? src = SelectedSourceKey;
        string? dst = SelectedDestKey;
        if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(dst)) return;

        bool isSameProvider = src == dst;
        string? srcTokenPath = src == "folder"
            ? SourceFolderBox.Text?.Trim()
            : ResolveTokenPath(src);
        string? dstTokenPath = dst == "folder"
            ? DestFolderBox.Text?.Trim()
            : (isSameProvider ? GetStagingPath(dst) : ResolveTokenPath(dst));

        await StartMigrationInternalAsync(src, dst, srcTokenPath, dstTokenPath, isSameProvider,
            _srcAccountLabel, _dstAccountLabel);
    }

    private async Task StartMigrationInternalAsync(
        string src, string dst,
        string? srcTokenPath, string? dstTokenPath,
        bool isSameProvider,
        string? srcLabel, string? dstLabel)
    {
        StartButton.IsEnabled = false;
        SetValidation(S.Get("Migration_CheckingCredentials"), isError: false);

        var (srcOk, srcMsg) = await Task.Run(() => CheckProviderAuth(src, srcTokenPath, isDestination: false));
        if (!srcOk)
        {
            SetValidation($"Source ({GetProviderLabel(src)}): {srcMsg}", isError: true);
            UpdateStartButtonState();
            return;
        }

        var (dstOk, dstMsg) = await Task.Run(() => CheckProviderAuth(dst, dstTokenPath, isDestination: true));
        if (!dstOk)
        {
            SetValidation($"Destination ({GetProviderLabel(dst)}): {dstMsg}", isError: true);
            UpdateStartButtonState();
            return;
        }

        _lastSrc = src;
        _lastDst = dst;
        _lastSrcTokenPath = srcTokenPath;
        _lastDstTokenPath = dstTokenPath;
        _lastWasSameProvider = isSameProvider;
        _lastSrcLabel = srcLabel;
        _lastDstLabel = dstLabel;

        ConfigPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        ResultPanel.Visibility = Visibility.Collapsed;

        ProgressBar.Value = 0;
        ProgressBar.IsIndeterminate = true; // until the CLI reports its file total
        ProgressStatus.Text = S.Get("Migration_Starting");
        ProgressDetail.Text = "";
        ProgressSpeed.Text = "";
        ProgressTitle.Text = FormatMigrationTitle(src, dst, isSameProvider, srcLabel, dstLabel);
        CancelButton.IsEnabled = true;

        _cts = new CancellationTokenSource();

        try
        {
            var result = await RunMigrationAsync(src, dst, srcTokenPath, dstTokenPath, _cts.Token);
            _lastResult = result;
            ShowResult(result);
        }
        catch (OperationCanceledException)
        {
            _lastResult = new MigrationResult { Cancelled = true };
            ShowResult(_lastResult);
        }
        catch (Exception ex)
        {
            _lastResult = new MigrationResult { Error = ex.Message };
            ShowResult(_lastResult);
        }
    }

    private static string FormatMigrationTitle(
        string src, string dst, bool isSameProvider, string? srcLabel, string? dstLabel)
    {
        string sName = GetProviderLabel(src);
        string dName = GetProviderLabel(dst);
        if (isSameProvider && !string.IsNullOrEmpty(srcLabel) && !string.IsNullOrEmpty(dstLabel))
            return $"{sName} ({srcLabel}) → {dName} ({dstLabel})";
        return $"{sName} → {dName}";
    }

    // ── CLI process ─────────────────────────────────────────────────────

    private async Task<MigrationResult> RunMigrationAsync(
        string src, string dst, string? srcTokenPath, string? dstTokenPath, CancellationToken cancel)
    {
        string? cliPath = EmbeddedCli.EnsureExtracted();
        if (string.IsNullOrEmpty(cliPath) || !File.Exists(cliPath))
            return new MigrationResult { Error = "Embedded CLI executable not available" };

        var result = new MigrationResult();
        var sw = Stopwatch.StartNew();

        var psi = new ProcessStartInfo
        {
            FileName = cliPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("migrate");
        psi.ArgumentList.Add(src);
        psi.ArgumentList.Add(dst);
        if (!string.IsNullOrEmpty(srcTokenPath))
        {
            psi.ArgumentList.Add("--src-token");
            psi.ArgumentList.Add(srcTokenPath);
        }
        if (!string.IsNullOrEmpty(dstTokenPath))
        {
            psi.ArgumentList.Add("--dst-token");
            psi.ArgumentList.Add(dstTokenPath);
        }

        using var process = new Process { StartInfo = psi };
        _cliProcess = process;

        try
        {
            process.Start();

            // Drain stderr concurrently so a full pipe buffer can never block
            // the child process (a classic deadlock when only stdout is read).
            var stderrTask = process.StandardError.ReadToEndAsync();

            string? line;
            var reader = process.StandardOutput;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if (cancel.IsCancellationRequested) break;
                if (line.Length == 0) continue;
                ProcessProgressLine(line, result, sw);
            }

            await process.WaitForExitAsync(cancel).ConfigureAwait(false);
            result.ExitCode = process.ExitCode;

            if (result.ExitCode != 0 && !result.Completed && string.IsNullOrEmpty(result.Error))
            {
                var err = await stderrTask.ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(err))
                    result.Error = err.Trim();
            }
        }
        finally
        {
            _cliProcess = null;
        }

        await Dispatcher.InvokeAsync(() => FlushProgress(result, sw, force: true));

        result.ElapsedSeconds = sw.Elapsed.TotalSeconds;
        return result;
    }

    private void ProcessProgressLine(string line, MigrationResult result, Stopwatch sw)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            string type = root.TryGetProperty("type", out var typeProp)
                ? typeProp.GetString() ?? "" : "";

            switch (type)
            {
                case "start":
                    result.Total = root.TryGetProperty("total", out var tp) ? tp.GetInt32() : 0;
                    result.Done = 0;
                    RequestProgressRefresh(result, sw, force: true);
                    break;

                case "progress":
                {
                    result.Done = root.TryGetProperty("done", out var dp) ? dp.GetInt32() : result.Done + 1;
                    result.CurrentFile = root.TryGetProperty("file", out var fp) ? fp.GetString() ?? "" : "";
                    result.TotalBytes += root.TryGetProperty("bytes", out var bp) ? bp.GetInt64() : 0;
                    result.Migrated++;
                    RequestProgressRefresh(result, sw);
                    break;
                }

                case "skip":
                {
                    result.Done = root.TryGetProperty("done", out var sdp) ? sdp.GetInt32() : result.Done + 1;
                    result.Skipped++;
                    RequestProgressRefresh(result, sw);
                    break;
                }

                case "error" when root.TryGetProperty("file", out _):
                {
                    result.Done = root.TryGetProperty("done", out var edp) ? edp.GetInt32() : result.Done + 1;
                    result.LastError = root.TryGetProperty("message", out var emp)
                        ? emp.GetString() ?? "Unknown error" : "Unknown error";
                    string errFile = root.TryGetProperty("file", out var efp) ? efp.GetString() ?? "" : "";
                    result.Failed++;
                    result.FailedFiles.Add(errFile);
                    RequestProgressRefresh(result, sw, force: true);
                    break;
                }

                case "error":
                    result.Error = root.TryGetProperty("message", out var fmp)
                        ? fmp.GetString() ?? "Unknown error" : "Unknown error";
                    break;

                case "complete":
                    result.Migrated = root.TryGetProperty("migrated", out var mp) ? mp.GetInt32() : result.Migrated;
                    result.Skipped = root.TryGetProperty("skipped", out var sp) ? sp.GetInt32() : result.Skipped;
                    result.Failed = root.TryGetProperty("failed", out var flp) ? flp.GetInt32() : result.Failed;
                    result.TotalBytes = root.TryGetProperty("total_bytes", out var tbp) ? tbp.GetInt64() : result.TotalBytes;
                    result.Completed = true;
                    break;

                case "status":
                {
                    result.StatusMessage = root.TryGetProperty("message", out var smp)
                        ? smp.GetString() ?? "" : "";
                    int sDone = root.TryGetProperty("done", out var sdop) ? sdop.GetInt32() : -1;
                    int sTotal = root.TryGetProperty("total", out var stop) ? stop.GetInt32() : -1;
                    int sFound = root.TryGetProperty("found", out var sfp) ? sfp.GetInt32() : -1;
                    result.StatusDone = sDone;
                    result.StatusTotal = sTotal;
                    result.StatusFound = sFound;
                    RequestProgressRefresh(result, sw, force: true);
                    break;
                }
            }
        }
        catch (JsonException) { }
    }

    private long _lastUiTicks;
    private volatile bool _uiRefreshQueued;
    private const long UiRefreshIntervalTicks = TimeSpan.TicksPerSecond / 15;

    private void RequestProgressRefresh(MigrationResult result, Stopwatch sw, bool force = false)
    {
        long now = sw.Elapsed.Ticks;
        if (!force)
        {
            if (_uiRefreshQueued) return;
            if (now - System.Threading.Interlocked.Read(ref _lastUiTicks) < UiRefreshIntervalTicks) return;
        }

        System.Threading.Interlocked.Exchange(ref _lastUiTicks, now);
        _uiRefreshQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _uiRefreshQueued = false;
            FlushProgress(result, sw, force: false);
        });
    }

    private void FlushProgress(MigrationResult result, Stopwatch sw, bool force)
    {
        if (result.Total <= 0)
        {
            ProgressBar.IsIndeterminate = true;
            if (!string.IsNullOrEmpty(result.StatusMessage))
            {
                ProgressStatus.Text = result.StatusMessage;

                var parts = new List<string>();
                if (result.StatusTotal > 0)
                    parts.Add($"Account {Math.Max(result.StatusDone, 0)} / {result.StatusTotal}");
                if (result.StatusFound > 0)
                    parts.Add($"{result.StatusFound} file(s) found");
                ProgressDetail.Text = string.Join("  •  ", parts);
            }
            return;
        }

        ProgressBar.IsIndeterminate = false;
        ProgressBar.Maximum = result.Total;
        ProgressBar.Value = Math.Min(result.Done, result.Total);

        ProgressStatus.Text = result.Failed > 0
            ? $"{result.Done} / {result.Total} files ({result.Failed} failed)"
            : $"{result.Done} / {result.Total} files";

        if (!string.IsNullOrEmpty(result.CurrentFile))
            ProgressDetail.Text = result.CurrentFile;

        ProgressSpeed.Text = ComputeSpeedEta(result, sw);
    }

    // ── Speed / ETA ─────────────────────────────────────────────────────

    private static string ComputeSpeedEta(MigrationResult result, Stopwatch sw)
    {
        double elapsed = sw.Elapsed.TotalSeconds;
        if (elapsed < 1 || result.Total == 0) return "";

        int processed = result.Migrated + result.Skipped + result.Failed;
        double filesPerSec = processed / elapsed;
        int remaining = result.Total - processed;

        string speed = result.TotalBytes > 0
            ? $"{FormatBytes((long)(result.TotalBytes / elapsed))}/s"
            : $"{filesPerSec:F1} files/s";

        if (remaining <= 0 || filesPerSec < 0.01) return speed;
        double etaSec = remaining / filesPerSec;
        string eta = etaSec switch
        {
            < 60 => $"{(int)etaSec}s",
            < 3600 => $"{(int)(etaSec / 60)}m {(int)(etaSec % 60)}s",
            _ => $"{(int)(etaSec / 3600)}h {(int)((etaSec % 3600) / 60)}m"
        };

        return $"{speed}  •  ~{eta} remaining";
    }

    // ── Result display ──────────────────────────────────────────────────

    private void ShowResult(MigrationResult result)
    {
        Dispatcher.Invoke(() =>
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            ResultPanel.Visibility = Visibility.Visible;
            RetryButton.Visibility = Visibility.Collapsed;
            SwitchProviderButton.Visibility = Visibility.Collapsed;
            SwitchProviderButton.IsEnabled = true;
            SwitchProviderButton.Content = S.Get("Migration_SwitchProvider");

            if (result.Cancelled)
            {
                SetResultStyle(ResultKind.Warning);
                ResultTitle.Text = S.Get("Migration_Cancelled");
                ResultSummary.Text = $"Cancelled after migrating {result.Migrated} file(s).";
            }
            else if (!string.IsNullOrEmpty(result.Error))
            {
                SetResultStyle(ResultKind.Error);
                ResultTitle.Text = S.Get("Migration_Failed");
                ResultSummary.Text = result.Error;
            }
            else if (result.Failed > 0)
            {
                SetResultStyle(ResultKind.Warning);
                ResultTitle.Text = S.Get("Migration_CompleteWithErrors");
                ResultSummary.Text = $"Migrated: {result.Migrated}  |  Skipped: {result.Skipped}  |  Failed: {result.Failed}\n" +
                                     $"Total transferred: {FormatBytes(result.TotalBytes)}\n" +
                                     $"Last error: {result.LastError}";
                RetryButton.Visibility = Visibility.Visible;

                if (_lastWasSameProvider)
                {
                    // Keep active source credentials intact so Retry can re-read from source.
                    AppendResultLine(S.Get("Migration_PartialKeepSource"));
                    if (result.Migrated > 0 || result.Skipped > 0)
                        SwitchProviderButton.Visibility = Visibility.Visible;
                }
                else if (result.Migrated > 0 || result.Skipped > 0)
                {
                    AutoSwitchToDestination(result);
                }
            }
            else
            {
                SetResultStyle(ResultKind.Success);
                ResultTitle.Text = S.Get("Migration_Complete");
                ResultSummary.Text = $"Migrated: {result.Migrated}  |  Skipped (already existed): {result.Skipped}\n" +
                                     $"Total transferred: {FormatBytes(result.TotalBytes)}";
                if (result.Migrated > 0 || result.Skipped > 0)
                    AutoSwitchToDestination(result);
            }
        });
    }

    private void AutoSwitchToDestination(MigrationResult result)
    {
        if (_lastDst == null) return;

        // Cross-provider re-run onto an already-active non-folder provider: confirm only.
        if (!_lastWasSameProvider && _lastDst != "folder" && _activeProvider == _lastDst)
        {
            AppendResultLine(S.Format("Migration_NowUsing", GetProviderLabel(_lastDst)));
            SwitchProviderButton.Visibility = Visibility.Collapsed;
            RefreshActiveProviderBanner();
            return;
        }

        var (ok, _) = TryPromoteAndSwitchDestination(_lastDst, _lastDstTokenPath, _lastWasSameProvider);
        if (ok)
        {
            string label = !string.IsNullOrEmpty(_lastDstLabel) && _lastWasSameProvider
                ? $"{GetProviderLabel(_lastDst)} ({_lastDstLabel})"
                : GetProviderLabel(_lastDst);
            AppendResultLine(S.Format("Migration_SwitchedToActive", label));
            AppendResultLine(S.Get("Migration_RestartSteamHint"));
            SwitchProviderButton.Visibility = Visibility.Collapsed;
            RefreshActiveProviderBanner();
        }
        else
        {
            SwitchProviderButton.Visibility = Visibility.Visible;
        }
    }

    private void AppendResultLine(string line)
    {
        ResultSummary.Text = string.IsNullOrEmpty(ResultSummary.Text)
            ? line
            : ResultSummary.Text + "\n\n" + line;
    }

    private enum ResultKind { Success, Warning, Error }

    private void SetResultStyle(ResultKind kind)
    {
        (byte r, byte g, byte b, Wpf.Ui.Controls.SymbolRegular icon) = kind switch
        {
            ResultKind.Success => ((byte)0x47, (byte)0x9F, (byte)0x42, Wpf.Ui.Controls.SymbolRegular.CheckmarkCircle24),
            ResultKind.Warning => ((byte)0xC8, (byte)0x8A, (byte)0x2C, Wpf.Ui.Controls.SymbolRegular.Warning24),
            _                  => ((byte)0xC4, (byte)0x3B, (byte)0x3B, Wpf.Ui.Controls.SymbolRegular.ErrorCircle24),
        };

        var accent = Color.FromRgb(r, g, b);
        ResultBorder.Background = new SolidColorBrush(Color.FromArgb(0x28, r, g, b));
        ResultBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x80, r, g, b));
        ResultIconBadge.Background = new SolidColorBrush(Color.FromArgb(0x40, r, g, b));
        ResultIcon.Symbol = icon;
        ResultIcon.Foreground = new SolidColorBrush(accent);
    }

    // ── Result actions ──────────────────────────────────────────────────

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        SetValidation("", isError: false);
        ConfigPanel.Visibility = Visibility.Visible;
        ProgressPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;
        ValidateAndScan();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        try { _cliProcess?.Kill(entireProcessTree: true); } catch { }
        CancelButton.IsEnabled = false;
        ProgressStatus.Text = S.Get("Migration_Cancelling");
    }

    private async void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastSrc == null || _lastDst == null) return;
        ResultPanel.Visibility = Visibility.Collapsed;
        ConfigPanel.Visibility = Visibility.Visible;
        await StartMigrationInternalAsync(
            _lastSrc, _lastDst, _lastSrcTokenPath, _lastDstTokenPath,
            _lastWasSameProvider, _lastSrcLabel, _lastDstLabel);
    }

    private async void SwitchProviderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastDst == null) return;

        if (_lastWasSameProvider && (_lastResult?.Failed ?? 0) > 0)
        {
            bool confirmed = await Dialog.ConfirmAsync(
                S.Get("Migration_SwitchProvider"),
                S.Get("Migration_SwitchAnywayConfirm"));
            if (!confirmed) return;
        }

        var (ok, err) = TryPromoteAndSwitchDestination(_lastDst, _lastDstTokenPath, _lastWasSameProvider);
        if (ok)
        {
            SwitchProviderButton.IsEnabled = false;
            RetryButton.Visibility = Visibility.Collapsed;
            string label = !string.IsNullOrEmpty(_lastDstLabel) && _lastWasSameProvider
                ? $"{GetProviderLabel(_lastDst)} ({_lastDstLabel})"
                : GetProviderLabel(_lastDst);
            SwitchProviderButton.Content = S.Format("Migration_SwitchedTo", label);
            AppendResultLine(S.Get("Migration_RestartSteamHint"));
            RefreshActiveProviderBanner();
        }
        else
        {
            await Dialog.ShowErrorAsync("Error", $"Failed to update config: {err}");
        }
    }

    // Promotes staged credentials (when same-provider cloud) and writes the active
    // provider + path into config.json.
    private (bool ok, string? error) TryPromoteAndSwitchDestination(
        string provider, string? dstTokenPath, bool isSameProvider)
    {
        try
        {
            var configPath = SteamDetector.GetConfigFilePath();

            if (provider == "folder")
            {
                if (string.IsNullOrWhiteSpace(dstTokenPath))
                    return (false, "Destination folder path is empty");

                ConfigHelper.SaveConfig(configPath,
                    new[] { "provider", "token_path", "sync_path" },
                    writer =>
                    {
                        writer.WriteString("provider", "folder");
                        writer.WriteString("sync_path", dstTokenPath);
                    });
                _activeProvider = "folder";
                return (true, null);
            }

            var activeTokenPath = ResolveTokenPath(provider);
            if (string.IsNullOrEmpty(activeTokenPath))
                return (false, $"Could not resolve token path for {GetProviderLabel(provider)}");

            if (isSameProvider)
            {
                if (string.IsNullOrEmpty(dstTokenPath) || !File.Exists(dstTokenPath))
                    return (false, "Staged destination credentials not found");

                // Backup previous active credentials before replacing.
                if (File.Exists(activeTokenPath))
                {
                    var prevBytes = File.ReadAllBytes(activeTokenPath);
                    FileUtils.AtomicWriteAllBytes(activeTokenPath + ".prev", prevBytes);
                }

                // Atomically promote staged credentials into the active slot.
                var newBytes = File.ReadAllBytes(dstTokenPath);
                FileUtils.AtomicWriteAllBytes(activeTokenPath, newBytes);
            }

            // Preserve and update per-provider token_paths registry.
            var tokenPaths = new Dictionary<string, string>();
            if (File.Exists(configPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
                    if (doc.RootElement.TryGetProperty("token_paths", out var tps) &&
                        tps.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in tps.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.String)
                                tokenPaths[prop.Name] = prop.Value.GetString() ?? "";
                        }
                    }
                }
                catch { }
            }
            tokenPaths[provider] = activeTokenPath;

            ConfigHelper.SaveConfig(configPath,
                new[] { "provider", "token_path", "sync_path", "token_paths" },
                writer =>
                {
                    writer.WriteString("provider", provider);
                    writer.WriteString("token_path", activeTokenPath);
                    writer.WritePropertyName("token_paths");
                    writer.WriteStartObject();
                    foreach (var (key, value) in tokenPaths)
                        writer.WriteString(key, value);
                    writer.WriteEndObject();
                });

            if (isSameProvider && !string.IsNullOrEmpty(dstTokenPath) &&
                !string.Equals(dstTokenPath, activeTokenPath, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(dstTokenPath); } catch { }
            }

            _activeProvider = provider;
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static string GetProviderLabel(string key) => key switch
    {
        "gdrive" => "Google Drive",
        "onedrive" => "OneDrive",
        "r2" => "Cloudflare R2",
        "s3" => "S3 Compatible",
        "folder" => "Folder / Local",
        "local" => "Folder / Local",
        _ => key
    };

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB"
    };

    // ── Models ──────────────────────────────────────────────────────────

    private class MigrationResult
    {
        public int Migrated;
        public int Skipped;
        public int Failed;
        public int Total;
        public int Done;
        public long TotalBytes;
        public int ExitCode;
        public double ElapsedSeconds;
        public string? Error;
        public string? LastError;
        public string? CurrentFile;
        public bool Completed; // CLI emitted a terminal "complete" line
        public bool Cancelled;

        // Pre-enumeration status (before the "start" file total is known).
        public string? StatusMessage;
        public int StatusDone = -1;
        public int StatusTotal = -1;
        public int StatusFound = -1;
        public List<string> FailedFiles = new();
    }
}

/// <summary>Lightweight app info for the source provider scan.</summary>
public class MigrationAppInfo : INotifyPropertyChanged
{
    public string AppId { get; set; } = "";
    public string AccountId { get; set; } = "";

    public string DisplayName => !string.IsNullOrEmpty(Name) ? Name : $"App {AppId}";

    private string _name = "";
    public string Name
    {
        get => _name;
        set { _name = value; Notify(nameof(Name)); Notify(nameof(DisplayName)); }
    }

    private string? _headerUrl;
    public string? HeaderUrl
    {
        get => _headerUrl;
        set { _headerUrl = value; Notify(nameof(HeaderUrl)); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify(string n) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
