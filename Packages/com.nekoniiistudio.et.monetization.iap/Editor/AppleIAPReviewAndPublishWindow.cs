#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ET.Monetization;
using UnityEditor;
using UnityEngine;
using Process = System.Diagnostics.Process;
using ProcessStartInfo = System.Diagnostics.ProcessStartInfo;

namespace ET.Monetization.Editor
{
    /// <summary>
    /// Editor window under ETools/Apple App Store - Review and Publish IAP.
    /// Allows reviewing IAP items from the project catalog, validating Apple App Store Connect constraints,
    /// inspecting REST JSON payloads, and publishing/syncing directly to the App Store Connect REST API (inAppPurchasesV2).
    /// Reference: https://developer.apple.com/documentation/appstoreconnectapi/in-app_purchase
    /// </summary>
    public class AppleIAPReviewAndPublishWindow : EditorWindow
    {
        private const string AppStoreConnectUsersUrl = "https://appstoreconnect.apple.com/access/integrations/api";
        private const string AppStoreConnectDocsUrl = "https://developer.apple.com/documentation/appstoreconnectapi/in-app_purchase";
        private const string AppleApiV1BaseUrl = "https://api.appstoreconnect.apple.com/v1";
        private const string AppleApiV2BaseUrl = "https://api.appstoreconnect.apple.com/v2";

        private const string PrefKeyBundleId = "ETools_AppleIAP_BundleId";
        private const string PrefKeyAppId = "ETools_AppleIAP_AppId";
        private const string PrefKeyKeyId = "ETools_AppleIAP_KeyId";
        private const string PrefKeyIssuerId = "ETools_AppleIAP_IssuerId";
        private const string PrefKeyP8Path = "ETools_AppleIAP_P8Path";
        private const string PrefKeyAuthMode = "ETools_AppleIAP_AuthMode";
        private const string PrefKeyDefaultLocale = "ETools_AppleIAP_DefaultLocale";
        private const string PrefKeyBaseTerritory = "ETools_AppleIAP_BaseTerritory";
        private const string PrefKeyReviewNote = "ETools_AppleIAP_ReviewNote";
        private const string PrefKeyReviewScreenshotPath = "ETools_AppleIAP_ReviewScreenshotPath";

        private const int MaxAppleRefNameLength = 64;
        private const int MaxAppleDisplayNameLength = 30;
        private const int MaxAppleDescLength = 45;

        private const float ColUseWidth = 30f;
        private const float ColIconWidth = 44f;
        private const float ColSkuWidth = 135f;
        private const float ColShelfWidth = 95f;
        private const float ColTypeWidth = 110f;
        private const float ColRefNameWidth = 140f;
        private const float ColDisplayNameWidth = 140f;
        private const float ColDescMinWidth = 180f;
        private const float ColTagWidth = 140f;
        private const float ColSyncWidth = 125f;
        private const float ColActionsWidth = 135f;

        public enum AuthMode
        {
            PrivateKeyP8 = 0,
            DirectBearerToken = 1
        }

        public enum RemoteSyncStatus
        {
            Unchecked = 0,
            Checking = 1,
            NewOnAppStore = 2,
            ExistsOnAppStore = 3,
            PublishedSuccess = 4,
            Error = 5
        }

        [Serializable]
        public class AppleIAPReviewEntry
        {
            public bool selected = true;
            public string shelfId = "";
            public string productId = "";
            public Sprite icon;
            public bool isConsumable = true;
            public string state = "READY_TO_SUBMIT";
            public string locale = "en-US";
            public string referenceName = "";
            public string displayName = "";
            public string description = "";
            public IAPPriceTag priceTag = IAPPriceTag.tag_0_99;
            public float priceUsd = 0.99f;
            public RemoteSyncStatus syncStatus = RemoteSyncStatus.Unchecked;
            public string statusMessage = "Not checked";
            public string remoteIapId = "";
            public string remoteLocId = "";
        }

        private static readonly HttpClient SharedHttpClient = new HttpClient();

        private readonly List<AppleIAPReviewEntry> _entries = new List<AppleIAPReviewEntry>();
        private readonly List<string> _logs = new List<string>();

        private AuthMode _authMode = AuthMode.PrivateKeyP8;
        private string _bundleId = "";
        private string _appleAppId = "";
        private string _keyId = "";
        private string _issuerId = "";
        private string _p8KeyPath = "";
        private string _directAccessToken = "";
        private string _cachedJwtToken = "";
        private DateTime _cachedJwtExpiryUtc = DateTime.MinValue;

        private string _defaultLocale = "en-US";
        private string _baseTerritory = "USA";
        private string _reviewNote = "In-game purchase item for Neko Seek.";
        private string _reviewScreenshotPath = "";
        private static List<string> _cachedTerritoryIds = new List<string>();

        private bool _showGettingStartedHelp = false;
        private bool _showPayloadPreview = false;
        private string _previewPayloadText = "";
        private string _previewProductId = "";

        private bool _isBusy = false;
        private bool _stylesInitialized = false;
        private GUIStyle _wrappedTextAreaStyle;
        private Vector2 _tableScrollPos = Vector2.zero;
        private Vector2 _logScrollPos = Vector2.zero;
        private Vector2 _previewScrollPos = Vector2.zero;

        private void EnsureStyles()
        {
            if (_stylesInitialized)
            {
                return;
            }
            _wrappedTextAreaStyle = new GUIStyle(EditorStyles.textArea)
            {
                wordWrap = true
            };
            _stylesInitialized = true;
        }

        [MenuItem("ETools/Apple App Store - Review and Publish IAP", priority = 10)]
        public static void ShowWindow()
        {
            AppleIAPReviewAndPublishWindow window = GetWindow<AppleIAPReviewAndPublishWindow>("Apple IAP Review & Publish");
            window.minSize = new Vector2(1100f, 650f);
            window.Show();
        }

        private void OnEnable()
        {
            LoadPreferences();
            ReloadFromCatalog();
        }

        private void OnDisable()
        {
            SavePreferences();
        }

        private void LoadPreferences()
        {
            string defaultBundle = PlayerSettings.GetApplicationIdentifier(BuildTargetGroup.iOS);
            if (string.IsNullOrEmpty(defaultBundle))
            {
                defaultBundle = Application.identifier;
            }

            _bundleId = EditorPrefs.GetString(PrefKeyBundleId, defaultBundle);
            _appleAppId = EditorPrefs.GetString(PrefKeyAppId, "");
            _keyId = EditorPrefs.GetString(PrefKeyKeyId, "");
            _issuerId = EditorPrefs.GetString(PrefKeyIssuerId, "");
            _p8KeyPath = EditorPrefs.GetString(PrefKeyP8Path, "");
            _authMode = (AuthMode)EditorPrefs.GetInt(PrefKeyAuthMode, (int)AuthMode.PrivateKeyP8);
            _defaultLocale = EditorPrefs.GetString(PrefKeyDefaultLocale, "en-US");
            _baseTerritory = EditorPrefs.GetString(PrefKeyBaseTerritory, "USA");
            _reviewNote = EditorPrefs.GetString(PrefKeyReviewNote, "In-game purchase item for Neko Seek.");
            _reviewScreenshotPath = EditorPrefs.GetString(PrefKeyReviewScreenshotPath, "");
        }

        private void SavePreferences()
        {
            EditorPrefs.SetString(PrefKeyBundleId, _bundleId);
            EditorPrefs.SetString(PrefKeyAppId, _appleAppId);
            EditorPrefs.SetString(PrefKeyKeyId, _keyId);
            EditorPrefs.SetString(PrefKeyIssuerId, _issuerId);
            EditorPrefs.SetString(PrefKeyP8Path, _p8KeyPath);
            EditorPrefs.SetInt(PrefKeyAuthMode, (int)_authMode);
            EditorPrefs.SetString(PrefKeyDefaultLocale, _defaultLocale);
            EditorPrefs.SetString(PrefKeyBaseTerritory, _baseTerritory);
            EditorPrefs.SetString(PrefKeyReviewNote, _reviewNote);
            EditorPrefs.SetString(PrefKeyReviewScreenshotPath, _reviewScreenshotPath);
        }

        private void OnGUI()
        {
            DrawTopBanner();
            EditorGUILayout.Space(4f);

            if (_showGettingStartedHelp)
            {
                DrawGettingStartedGuide();
                EditorGUILayout.Space(4f);
            }

            DrawApiConfigurationSection();
            EditorGUILayout.Space(6f);

            DrawToolbarActions();
            EditorGUILayout.Space(4f);

            DrawProductReviewTable();

            if (_showPayloadPreview)
            {
                EditorGUILayout.Space(4f);
                DrawPayloadPreviewSection();
            }

            EditorGUILayout.Space(4f);
            DrawActivityLogSection();
        }

        // ─────────────────────────────────────────────────────────────────────
        // UI Sections
        // ─────────────────────────────────────────────────────────────────────

        private void DrawTopBanner()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();

            GUILayout.Label("Apple App Store Connect IAP Review & Publisher (inAppPurchasesV2)", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();

            string helpLabel = _showGettingStartedHelp ? "Hide Setup Guide" : "? Getting Started Guide";
            if (GUILayout.Button(helpLabel, GUILayout.Width(160f)))
            {
                _showGettingStartedHelp = !_showGettingStartedHelp;
            }

            if (GUILayout.Button("App Store Connect Integrations", GUILayout.Width(190f)))
            {
                Application.OpenURL(AppStoreConnectUsersUrl);
            }

            if (GUILayout.Button("App Store Connect API Docs", GUILayout.Width(170f)))
            {
                Application.OpenURL(AppStoreConnectDocsUrl);
            }

            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
        }

        private void DrawGettingStartedGuide()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("App Store Connect REST API (inAppPurchasesV2) - Setup Checklist", EditorStyles.boldLabel);

            EditorGUILayout.HelpBox(
                "1. API Key Generation: Go to App Store Connect -> Users and Access -> Integrations -> In-App Purchase (or App Store Connect API).\n" +
                "2. Create API Key: Click '+' to generate a new key with 'Admin' or 'App Manager' role.\n" +
                "3. Copy Credentials: Note your 10-character 'Key ID' and copy the 'Issuer ID' (UUID format) shown at the top.\n" +
                "4. Download .p8 Key: Download 'AuthKey_<KeyID>.p8' and select it in the file picker below (Apple only allows downloading once!).\n" +
                "5. Auto-Fetch App ID: Enter your iOS Bundle ID and click 'Test Auth & Fetch App ID' to verify credentials and auto-resolve the numeric Apple App ID.\n" +
                "6. Publish Products: Click 'Publish Selected to App Store'. The tool will create each IAP (inAppPurchasesV2), set en-US display name and description (inAppPurchaseLocalizations), link the price tier (inAppPurchasePriceSchedules with baseTerritory USA), configure worldwide availability across all 175 storefronts (inAppPurchaseAvailabilities), and commit review screenshots.\n" +
                "7. Review Requirements (Availability & Screenshot):\n" +
                "   • Availability: Apple requires all IAPs to be explicitly cleared for sale in territories. Click 'Set Availability Across All Storefronts (Selected)' to configure all 175 App Store territories automatically.\n" +
                "   • Review Screenshot: Apple strictly requires an in-game Shop screenshot (at least 640x920 px) showing the item in the app before an IAP can be added to review. Select a screenshot above and click 'Upload & Commit Review Screenshot (Selected)'.\n" +
                "• Apple Pricing Model: Unlike Google Play (which allows custom prices per country/region), Apple App Store enforces Base Territory Pricing (default: USA). When a USD price tier is assigned, Apple StoreKit automatically calculates, equalizes, and manages localized prices and taxes across all 175 App Store storefronts worldwide based on standard Apple tiers and exchange rates.",
                MessageType.Info);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Open App Store Connect Integrations"))
            {
                Application.OpenURL(AppStoreConnectUsersUrl);
            }
            if (GUILayout.Button("Open Apple In-App Purchase API Docs"))
            {
                Application.OpenURL(AppStoreConnectDocsUrl);
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
        }

        private void DrawApiConfigurationSection()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("1. App Store Connect API Credentials & App Identifier", EditorStyles.boldLabel);

            // Bundle ID & App ID Row
            EditorGUILayout.BeginHorizontal();
            _bundleId = EditorGUILayout.TextField("iOS Bundle Identifier", _bundleId);
            if (GUILayout.Button("Use iOS PlayerSettings", GUILayout.Width(150f)))
            {
                _bundleId = PlayerSettings.GetApplicationIdentifier(BuildTargetGroup.iOS);
                if (string.IsNullOrEmpty(_bundleId))
                {
                    _bundleId = Application.identifier;
                }
                SavePreferences();
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.BeginHorizontal();
            _appleAppId = EditorGUILayout.TextField("Apple Numeric App ID", _appleAppId);
            GUI.enabled = !_isBusy;
            if (GUILayout.Button("Fetch via API", GUILayout.Width(150f)))
            {
                _ = TestAuthenticationAndFetchAppIdAsync();
            }
            GUI.enabled = true;
            EditorGUILayout.EndHorizontal();

            // Auth Mode Row
            _authMode = (AuthMode)EditorGUILayout.EnumPopup("Authentication Method", _authMode);

            if (_authMode == AuthMode.PrivateKeyP8)
            {
                EditorGUILayout.BeginHorizontal();
                _issuerId = EditorGUILayout.TextField("Issuer ID (UUID)", _issuerId);
                _keyId = EditorGUILayout.TextField("Key ID (10 chars)", _keyId, GUILayout.Width(220f));
                EditorGUILayout.EndHorizontal();

                EditorGUILayout.BeginHorizontal();
                _p8KeyPath = EditorGUILayout.TextField("AuthKey (.p8) Private Key", _p8KeyPath);
                if (GUILayout.Button("Browse...", GUILayout.Width(85f)))
                {
                    string selected = EditorUtility.OpenFilePanel("Select App Store Connect .p8 Private Key", "", "p8");
                    if (!string.IsNullOrEmpty(selected))
                    {
                        _p8KeyPath = selected;
                        _cachedJwtToken = "";
                        SavePreferences();
                    }
                }
                EditorGUILayout.EndHorizontal();
            }
            else
            {
                _directAccessToken = EditorGUILayout.PasswordField("Direct Bearer JWT Token", _directAccessToken);
            }

            // Options Row: Locale, Base Territory, Review Note
            EditorGUILayout.BeginHorizontal();
            _defaultLocale = EditorGUILayout.TextField("Default Locale", _defaultLocale, GUILayout.Width(220f));
            GUILayout.Space(8f);
            _baseTerritory = EditorGUILayout.TextField("Base Territory (ISO-3)", _baseTerritory, GUILayout.Width(200f));
            GUILayout.Space(8f);
            _reviewNote = EditorGUILayout.TextField("Review Note", _reviewNote);
            EditorGUILayout.EndHorizontal();

            // Review Screenshot Row
            EditorGUILayout.BeginHorizontal();
            _reviewScreenshotPath = EditorGUILayout.TextField("Review Screenshot (min 640x920)", _reviewScreenshotPath);
            if (GUILayout.Button("Browse...", GUILayout.Width(75f)))
            {
                string selected = EditorUtility.OpenFilePanel("Select Review Screenshot (PNG/JPG, min 640x920)", "", "png,jpg,jpeg");
                if (!string.IsNullOrEmpty(selected))
                {
                    _reviewScreenshotPath = selected;
                    SavePreferences();
                }
            }
            if (GUILayout.Button("Capture GameView", GUILayout.Width(130f)))
            {
                string dir = Path.Combine(Application.dataPath, "../Build/Screenshots");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, $"IAP_Review_Screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                ScreenCapture.CaptureScreenshot(path);
                _reviewScreenshotPath = path;
                SavePreferences();
                AppendLog($"[Screenshot] Captured GameView screenshot to '{path}'.");
            }
            EditorGUILayout.EndHorizontal();

            // Screenshot Status & Dimensions Validation
            if (!string.IsNullOrEmpty(_reviewScreenshotPath))
            {
                if (File.Exists(_reviewScreenshotPath))
                {
                    try
                    {
                        byte[] bytes = File.ReadAllBytes(_reviewScreenshotPath);
                        Texture2D tex = new Texture2D(2, 2);
                        if (tex.LoadImage(bytes))
                        {
                            bool validSize = (tex.width >= 640 && tex.height >= 920) || (tex.width >= 920 && tex.height >= 640);
                            if (validSize)
                            {
                                EditorGUILayout.HelpBox($"✓ Review Screenshot Ready: {Path.GetFileName(_reviewScreenshotPath)} ({tex.width}x{tex.height} px, {bytes.Length / 1024} KB). Meets Apple minimum 640x920 px requirement.", MessageType.Info);
                            }
                            else
                            {
                                EditorGUILayout.HelpBox($"⚠ Review Screenshot Warning: {Path.GetFileName(_reviewScreenshotPath)} is {tex.width}x{tex.height} px. Apple requires at least 640x920 px. Please use a higher-resolution screenshot.", MessageType.Warning);
                            }
                            DestroyImmediate(tex);
                        }
                    }
                    catch { }
                }
                else
                {
                    EditorGUILayout.HelpBox($"Review Screenshot file not found: {_reviewScreenshotPath}", MessageType.Error);
                }
            }
            else
            {
                EditorGUILayout.HelpBox("Apple Review Requirement: You must attach a screenshot of your in-game Shop / Store (min 640x920 px) to submit IAPs for review. Select a screenshot above to auto-upload to all IAPs.", MessageType.None);
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawToolbarActions()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();

            GUI.enabled = !_isBusy;

            if (GUILayout.Button("Reload from Catalog", GUILayout.Height(26f), GUILayout.Width(155f)))
            {
                ReloadFromCatalog();
            }

            if (GUILayout.Button("Save to Catalog", GUILayout.Height(26f), GUILayout.Width(135f)))
            {
                SaveEntriesToCatalog();
            }

            if (GUILayout.Button("Select All", GUILayout.Height(26f), GUILayout.Width(80f)))
            {
                SetAllSelected(true);
            }

            if (GUILayout.Button("Select None", GUILayout.Height(26f), GUILayout.Width(85f)))
            {
                SetAllSelected(false);
            }

            if (GUILayout.Button("Export CSV / JSON", GUILayout.Height(26f), GUILayout.Width(130f)))
            {
                IAPCostExporter.ExportIAPCost();
                AppendLog("Exported CSV and JSON catalogs to ./Build via IAPCostExporter.");
            }

            GUILayout.Label("ℹ️ Base Territory Pricing (USA -> 175 Storefronts)", EditorStyles.miniLabel, GUILayout.Height(26f));

            GUILayout.FlexibleSpace();

            if (GUILayout.Button("Test Auth & Fetch App ID", GUILayout.Height(26f), GUILayout.Width(165f)))
            {
                _ = TestAuthenticationAndFetchAppIdAsync();
            }

            if (GUILayout.Button("Check Remote (All)", GUILayout.Height(26f), GUILayout.Width(135f)))
            {
                _ = FetchRemoteProductsAsync();
            }

            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.35f, 0.85f, 0.45f);
            if (GUILayout.Button("Publish Selected to App Store", GUILayout.Height(26f), GUILayout.Width(210f)))
            {
                if (EditorUtility.DisplayDialog(
                    "Publish IAP Items to Apple App Store Connect",
                    $"Are you sure you want to publish {CountSelected()} selected item(s) to Apple App ID '{_appleAppId}' (Bundle: '{_bundleId}')?\n\n" +
                    "This creates inAppPurchasesV2 items, sets en-US store listings, assigns USA base territory pricing schedules, configures worldwide availability, and commits review screenshots.",
                    "Publish Now",
                    "Cancel"))
                {
                    _ = PublishSelectedProductsAsync();
                }
            }
            GUI.backgroundColor = prevBg;

            GUI.enabled = true;

            EditorGUILayout.EndHorizontal();

            // Direct review requirements actions row
            EditorGUILayout.Space(2f);
            EditorGUILayout.BeginHorizontal();
            GUI.enabled = !_isBusy;
            GUILayout.Label("Direct Action Tools:", EditorStyles.miniBoldLabel, GUILayout.Width(130f));

            if (GUILayout.Button("🌐 Set Availability Across All Storefronts (Selected)", GUILayout.Height(23f)))
            {
                _ = SetAvailabilityForSelectedAsync();
            }

            if (GUILayout.Button("📸 Upload & Commit Review Screenshot (Selected)", GUILayout.Height(23f)))
            {
                _ = UploadScreenshotsForSelectedAsync();
            }
            GUI.enabled = true;
            EditorGUILayout.EndHorizontal();

            // Summary Bar
            int validCount = 0;
            int selectedCount = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].selected) selectedCount++;
                if (string.IsNullOrEmpty(ValidateEntry(_entries[i]))) validCount++;
            }

            EditorGUILayout.LabelField(
                $"Catalog Summary: {_entries.Count} Apple IAP(s) | {selectedCount} selected | {validCount}/{_entries.Count} pass local validation",
                EditorStyles.miniLabel);

            EditorGUILayout.EndVertical();
        }

        private void DrawProductReviewTable()
        {
            EnsureStyles();

            EditorGUILayout.BeginVertical(EditorStyles.helpBox, GUILayout.ExpandHeight(true));
            EditorGUILayout.LabelField("2. Review & Edit Apple In-App Purchases (Reference Name, Localizations, Price)", EditorStyles.boldLabel);

            _tableScrollPos = EditorGUILayout.BeginScrollView(_tableScrollPos);

            // Table Header inside ScrollView so it scrolls horizontally with content rows
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("Use", EditorStyles.miniBoldLabel, GUILayout.Width(ColUseWidth));
            GUILayout.Label("Icon", EditorStyles.miniBoldLabel, GUILayout.Width(ColIconWidth));
            GUILayout.Label("Product ID", EditorStyles.miniBoldLabel, GUILayout.Width(ColSkuWidth));
            GUILayout.Label("Shelf", EditorStyles.miniBoldLabel, GUILayout.Width(ColShelfWidth));
            GUILayout.Label("Type", EditorStyles.miniBoldLabel, GUILayout.Width(ColTypeWidth));
            GUILayout.Label($"Reference Name (max {MaxAppleRefNameLength})", EditorStyles.miniBoldLabel, GUILayout.Width(ColRefNameWidth));
            GUILayout.Label($"Display Name (max {MaxAppleDisplayNameLength})", EditorStyles.miniBoldLabel, GUILayout.Width(ColDisplayNameWidth));
            GUILayout.Label($"Description (max {MaxAppleDescLength})", EditorStyles.miniBoldLabel, GUILayout.MinWidth(ColDescMinWidth), GUILayout.ExpandWidth(true));
            GUILayout.Label("Price Tier (USD)", EditorStyles.miniBoldLabel, GUILayout.Width(ColTagWidth));
            GUILayout.Label("Sync State", EditorStyles.miniBoldLabel, GUILayout.Width(ColSyncWidth));
            GUILayout.Label("Actions", EditorStyles.miniBoldLabel, GUILayout.Width(ColActionsWidth));
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(2f);

            for (int i = 0; i < _entries.Count; i++)
            {
                DrawProductRow(_entries[i]);
                EditorGUILayout.Space(2f);
            }

            if (_entries.Count == 0)
            {
                EditorGUILayout.HelpBox("No IAP items loaded. Click 'Reload from Catalog' to populate products from UnityIAPDataAsset or GameData.", MessageType.Warning);
            }

            EditorGUILayout.EndScrollView();
            EditorGUILayout.EndVertical();
        }

        private void DrawProductRow(AppleIAPReviewEntry entry)
        {
            string validationError = ValidateEntry(entry);
            bool isValid = string.IsNullOrEmpty(validationError);

            float refHeight = Mathf.Max(38f, _wrappedTextAreaStyle.CalcHeight(new GUIContent(entry.referenceName), ColRefNameWidth) + 4f);
            float dispHeight = Mathf.Max(38f, _wrappedTextAreaStyle.CalcHeight(new GUIContent(entry.displayName), ColDisplayNameWidth) + 4f);
            float descHeight = Mathf.Max(38f, _wrappedTextAreaStyle.CalcHeight(new GUIContent(entry.description), ColDescMinWidth) + 4f);
            float rowHeight = Mathf.Max(refHeight, Mathf.Max(dispHeight, descHeight));

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();

            entry.selected = EditorGUILayout.Toggle(entry.selected, GUILayout.Width(ColUseWidth));

            entry.icon = (Sprite)EditorGUILayout.ObjectField(
                entry.icon,
                typeof(Sprite),
                false,
                GUILayout.Width(ColIconWidth),
                GUILayout.Height(38f));

            entry.productId = EditorGUILayout.TextField(entry.productId, GUILayout.Width(ColSkuWidth));

            GUILayout.Label(entry.shelfId, EditorStyles.miniLabel, GUILayout.Width(ColShelfWidth));

            int typeIdx = entry.isConsumable ? 0 : 1;
            int newTypeIdx = EditorGUILayout.Popup(typeIdx, new[] { "Consumable", "Non-Consumable" }, GUILayout.Width(ColTypeWidth));
            entry.isConsumable = newTypeIdx == 0;

            entry.referenceName = EditorGUILayout.TextArea(
                entry.referenceName,
                _wrappedTextAreaStyle,
                GUILayout.Width(ColRefNameWidth),
                GUILayout.Height(rowHeight));

            entry.displayName = EditorGUILayout.TextArea(
                entry.displayName,
                _wrappedTextAreaStyle,
                GUILayout.Width(ColDisplayNameWidth),
                GUILayout.Height(rowHeight));

            entry.description = EditorGUILayout.TextArea(
                entry.description,
                _wrappedTextAreaStyle,
                GUILayout.MinWidth(ColDescMinWidth),
                GUILayout.ExpandWidth(true),
                GUILayout.Height(rowHeight));

            EditorGUI.BeginChangeCheck();
            int curTag = (int)entry.priceTag;
            int newTag = EditorGUILayout.Popup(curTag, IAPPriceTagExtensions.DisplayLabels, GUILayout.Width(ColTagWidth));
            if (EditorGUI.EndChangeCheck() || newTag != curTag)
            {
                entry.priceTag = (IAPPriceTag)newTag;
                entry.priceUsd = entry.priceTag.ToUsd();
            }

            DrawSyncStatusBadge(entry, GUILayout.Width(ColSyncWidth));

            GUI.enabled = !_isBusy;
            if (GUILayout.Button("JSON", EditorStyles.miniButtonLeft, GUILayout.Width(40f)))
            {
                _previewProductId = entry.productId;
                _previewPayloadText = BuildApplePayloadPreview(entry);
                _showPayloadPreview = true;
            }
            if (GUILayout.Button("Check", EditorStyles.miniButtonMid, GUILayout.Width(44f)))
            {
                _ = CheckSingleProductAsync(entry);
            }
            if (GUILayout.Button("Pub", EditorStyles.miniButtonRight, GUILayout.Width(40f)))
            {
                _ = PublishSingleProductAsync(entry);
            }
            GUI.enabled = true;

            EditorGUILayout.EndHorizontal();

            if (!isValid)
            {
                EditorGUILayout.HelpBox($"Validation Issue ({entry.productId}): {validationError}", MessageType.Error);
            }
            else if (entry.syncStatus == RemoteSyncStatus.Error && !string.IsNullOrEmpty(entry.statusMessage))
            {
                EditorGUILayout.HelpBox($"API Error ({entry.productId}): {entry.statusMessage}", MessageType.Warning);
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawSyncStatusBadge(AppleIAPReviewEntry entry, GUILayoutOption widthOption)
        {
            Color prevColor = GUI.contentColor;
            string label = entry.statusMessage;

            switch (entry.syncStatus)
            {
                case RemoteSyncStatus.Checking:
                    GUI.contentColor = Color.yellow;
                    label = "Checking...";
                    break;
                case RemoteSyncStatus.NewOnAppStore:
                    GUI.contentColor = new Color(0.4f, 0.8f, 1f);
                    label = "New (Will Create)";
                    break;
                case RemoteSyncStatus.ExistsOnAppStore:
                    GUI.contentColor = new Color(0.5f, 1f, 0.6f);
                    label = "Exists on Apple";
                    break;
                case RemoteSyncStatus.PublishedSuccess:
                    GUI.contentColor = Color.green;
                    label = "Published OK";
                    break;
                case RemoteSyncStatus.Error:
                    GUI.contentColor = new Color(1f, 0.45f, 0.45f);
                    label = "Error (See below)";
                    break;
                default:
                    label = "Unchecked";
                    break;
            }

            GUILayout.Label(label, EditorStyles.miniBoldLabel, widthOption);
            GUI.contentColor = prevColor;
        }

        private void DrawPayloadPreviewSection()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox, GUILayout.Height(175f));
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField($"App Store Connect REST Payload Preview — Product: {_previewProductId}", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Copy Payloads", EditorStyles.miniButton, GUILayout.Width(95f)))
            {
                EditorGUIUtility.systemCopyBuffer = _previewPayloadText;
                AppendLog($"Copied REST payloads for '{_previewProductId}' to clipboard.");
            }
            if (GUILayout.Button("Close", EditorStyles.miniButton, GUILayout.Width(55f)))
            {
                _showPayloadPreview = false;
            }
            EditorGUILayout.EndHorizontal();

            _previewScrollPos = EditorGUILayout.BeginScrollView(_previewScrollPos);
            EditorGUILayout.TextArea(_previewPayloadText, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
            EditorGUILayout.EndVertical();
        }

        private void DrawActivityLogSection()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox, GUILayout.Height(130f));
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("3. App Store Connect API Activity Log", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Copy Log", EditorStyles.miniButton, GUILayout.Width(75f)))
            {
                EditorGUIUtility.systemCopyBuffer = string.Join("\n", _logs);
                Debug.Log("[AppleIAPReviewAndPublish] Copied activity log to clipboard.");
            }
            if (GUILayout.Button("Clear Log", EditorStyles.miniButton, GUILayout.Width(75f)))
            {
                _logs.Clear();
            }
            EditorGUILayout.EndHorizontal();

            _logScrollPos = EditorGUILayout.BeginScrollView(_logScrollPos);
            for (int i = 0; i < _logs.Count; i++)
            {
                EditorGUILayout.LabelField(_logs[i], EditorStyles.wordWrappedMiniLabel);
            }
            EditorGUILayout.EndScrollView();
            EditorGUILayout.EndVertical();
        }

        // ─────────────────────────────────────────────────────────────────────
        // Data Loading, Saving & Validation
        // ─────────────────────────────────────────────────────────────────────

        public void ReloadFromCatalog()
        {
            _entries.Clear();

            var items = IAPCatalogAdapter.LoadCatalogItems(out string sourceDesc);
            if (items == null || items.Count == 0)
            {
                AppendLog($"[Warning] No IAP items found in project ({sourceDesc}).");
                return;
            }

            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                string initialRefName = SanitizeText(it.defaultTitle, MaxAppleRefNameLength);
                if (string.IsNullOrEmpty(initialRefName)) initialRefName = it.productId;

                string initialDisplayName = SanitizeText(it.defaultTitle, MaxAppleDisplayNameLength);
                if (string.IsNullOrEmpty(initialDisplayName)) initialDisplayName = it.productId;

                string initialDesc = SanitizeText(it.defaultDescription, MaxAppleDescLength);
                if (string.IsNullOrEmpty(initialDesc)) initialDesc = $"In-game {it.productId}";

                AppleIAPReviewEntry entry = new AppleIAPReviewEntry
                {
                    selected = true,
                    shelfId = it.shelfId,
                    productId = it.productId,
                    icon = it.icon,
                    isConsumable = it.isConsumable,
                    state = "READY_TO_SUBMIT",
                    locale = _defaultLocale,
                    referenceName = initialRefName,
                    displayName = initialDisplayName,
                    description = initialDesc,
                    priceTag = it.priceTag,
                    priceUsd = it.priceUsd,
                    syncStatus = RemoteSyncStatus.Unchecked,
                    statusMessage = "Unchecked"
                };

                _entries.Add(entry);
            }

            AppendLog($"Loaded {_entries.Count} unique Apple IAP item(s) from {sourceDesc}.");
        }

        public void SaveEntriesToCatalog()
        {
            var items = new List<IAPCatalogItem>();
            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                items.Add(new IAPCatalogItem
                {
                    shelfId = entry.shelfId,
                    productId = entry.productId,
                    icon = entry.icon,
                    isConsumable = entry.isConsumable,
                    priceTag = entry.priceTag,
                    priceUsd = entry.priceUsd,
                    defaultPriceString = $"$ {entry.priceUsd.ToString("0.##", CultureInfo.InvariantCulture)}",
                    defaultTitle = entry.displayName,
                    defaultDescription = entry.description
                });
            }

            bool success = IAPCatalogAdapter.SaveCatalogItems(items, out string msg);
            AppendLog(success ? $"[Success] {msg}" : $"[Warning] {msg}");
        }

        public static string ValidateEntry(AppleIAPReviewEntry entry)
        {
            if (string.IsNullOrEmpty(entry.productId))
            {
                return "productId cannot be empty.";
            }

            if (!Regex.IsMatch(entry.productId, @"^[a-zA-Z0-9][a-zA-Z0-9_.]*$"))
            {
                return "Apple Product ID must start with an alphanumeric character and contain only letters (a-z, A-Z), digits (0-9), underscores (_), or periods (.).";
            }

            if (entry.productId.Length > 255)
            {
                return "Apple Product ID cannot exceed 255 characters.";
            }

            if (string.IsNullOrEmpty(entry.referenceName))
            {
                return "Reference Name cannot be empty.";
            }

            if (entry.referenceName.Length > MaxAppleRefNameLength)
            {
                return $"Reference Name exceeds Apple limit of {MaxAppleRefNameLength} characters (current: {entry.referenceName.Length}).";
            }

            if (string.IsNullOrEmpty(entry.displayName))
            {
                return "Display Name (Localization) cannot be empty.";
            }

            if (entry.displayName.Length > MaxAppleDisplayNameLength)
            {
                return $"Display Name exceeds Apple limit of {MaxAppleDisplayNameLength} characters (current: {entry.displayName.Length}).";
            }

            if (string.IsNullOrEmpty(entry.description))
            {
                return "Description (Localization) cannot be empty.";
            }

            if (entry.description.Length > MaxAppleDescLength)
            {
                return $"Description exceeds Apple limit of {MaxAppleDescLength} characters (current: {entry.description.Length}).";
            }

            if (entry.priceUsd <= 0f)
            {
                return "Price must be greater than $0.00.";
            }

            return "";
        }

        // ─────────────────────────────────────────────────────────────────────
        // REST Payload Preview Builder
        // ─────────────────────────────────────────────────────────────────────

        public string BuildApplePayloadPreview(AppleIAPReviewEntry entry)
        {
            string typeStr = entry.isConsumable ? "CONSUMABLE" : "NON_CONSUMABLE";
            string appIdStr = string.IsNullOrEmpty(_appleAppId) ? "TARGET_APP_ID" : _appleAppId;
            string iapIdStr = string.IsNullOrEmpty(entry.remoteIapId) ? "CREATED_IAP_ID" : entry.remoteIapId;
            string priceFormatted = entry.priceUsd.ToString("0.00", CultureInfo.InvariantCulture);

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("// ─── Step 1: POST /v2/inAppPurchases ───────────────────────────");
            sb.AppendLine("{");
            sb.AppendLine("  \"data\": {");
            sb.AppendLine("    \"type\": \"inAppPurchases\",");
            sb.AppendLine("    \"attributes\": {");
            sb.AppendLine($"      \"name\": \"{EscapeJson(entry.referenceName)}\",");
            sb.AppendLine($"      \"productId\": \"{EscapeJson(entry.productId)}\",");
            sb.AppendLine($"      \"inAppPurchaseType\": \"{typeStr}\",");
            sb.AppendLine($"      \"reviewNote\": \"{EscapeJson(_reviewNote)}\"");
            sb.AppendLine("    },");
            sb.AppendLine("    \"relationships\": {");
            sb.AppendLine("      \"app\": {");
            sb.AppendLine("        \"data\": {");
            sb.AppendLine("          \"type\": \"apps\",");
            sb.AppendLine($"          \"id\": \"{appIdStr}\"");
            sb.AppendLine("        }");
            sb.AppendLine("      }");
            sb.AppendLine("    }");
            sb.AppendLine("  }");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("// ─── Step 2: POST /v1/inAppPurchaseLocalizations ────────────────");
            sb.AppendLine("{");
            sb.AppendLine("  \"data\": {");
            sb.AppendLine("    \"type\": \"inAppPurchaseLocalizations\",");
            sb.AppendLine("    \"attributes\": {");
            sb.AppendLine($"      \"name\": \"{EscapeJson(entry.displayName)}\",");
            sb.AppendLine($"      \"description\": \"{EscapeJson(entry.description)}\",");
            sb.AppendLine($"      \"locale\": \"{EscapeJson(entry.locale)}\"");
            sb.AppendLine("    },");
            sb.AppendLine("    \"relationships\": {");
            sb.AppendLine("      \"inAppPurchaseV2\": {");
            sb.AppendLine("        \"data\": {");
            sb.AppendLine("          \"type\": \"inAppPurchases\",");
            sb.AppendLine($"          \"id\": \"{iapIdStr}\"");
            sb.AppendLine("        }");
            sb.AppendLine("      }");
            sb.AppendLine("    }");
            sb.AppendLine("  }");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine($"// ─── Step 3: POST /v1/inAppPurchasePriceSchedules (Price: ${priceFormatted}) ───");
            sb.AppendLine("{");
            sb.AppendLine("  \"data\": {");
            sb.AppendLine("    \"type\": \"inAppPurchasePriceSchedules\",");
            sb.AppendLine("    \"relationships\": {");
            sb.AppendLine("      \"inAppPurchase\": {");
            sb.AppendLine("        \"data\": {");
            sb.AppendLine("          \"type\": \"inAppPurchases\",");
            sb.AppendLine($"          \"id\": \"{iapIdStr}\"");
            sb.AppendLine("        }");
            sb.AppendLine("      },");
            sb.AppendLine("      \"baseTerritory\": {");
            sb.AppendLine("        \"data\": {");
            sb.AppendLine("          \"type\": \"territories\",");
            sb.AppendLine($"          \"id\": \"{_baseTerritory}\"");
            sb.AppendLine("        }");
            sb.AppendLine("      },");
            sb.AppendLine("      \"manualPrices\": {");
            sb.AppendLine("        \"data\": [");
            sb.AppendLine("          {");
            sb.AppendLine("            \"type\": \"inAppPurchasePrices\",");
            sb.AppendLine("            \"id\": \"${temp-price-1}\"");
            sb.AppendLine("          }");
            sb.AppendLine("        ]");
            sb.AppendLine("      }");
            sb.AppendLine("    }");
            sb.AppendLine("  },");
            sb.AppendLine("  \"included\": [");
            sb.AppendLine("    {");
            sb.AppendLine("      \"type\": \"inAppPurchasePrices\",");
            sb.AppendLine("      \"id\": \"${temp-price-1}\",");
            sb.AppendLine("      \"attributes\": {");
            sb.AppendLine("        \"startDate\": null");
            sb.AppendLine("      },");
            sb.AppendLine("      \"relationships\": {");
            sb.AppendLine("        \"inAppPurchasePricePoint\": {");
            sb.AppendLine("          \"data\": {");
            sb.AppendLine("            \"type\": \"inAppPurchasePricePoints\",");
            sb.AppendLine("            \"id\": \"MATCHED_PRICE_POINT_ID\"");
            sb.AppendLine("          }");
            sb.AppendLine("        }");
            sb.AppendLine("      }");
            sb.AppendLine("    }");
            sb.AppendLine("  ]");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("// ─── Step 4: POST /v1/inAppPurchaseAvailabilities (Territory Availability) ───");
            sb.AppendLine("{");
            sb.AppendLine("  \"data\": {");
            sb.AppendLine("    \"type\": \"inAppPurchaseAvailabilities\",");
            sb.AppendLine("    \"attributes\": {");
            sb.AppendLine("      \"availableInNewTerritories\": true");
            sb.AppendLine("    },");
            sb.AppendLine("    \"relationships\": {");
            sb.AppendLine("      \"availableTerritories\": {");
            sb.AppendLine("        \"data\": [");
            sb.AppendLine("          { \"type\": \"territories\", \"id\": \"USA\" },");
            sb.AppendLine("          { \"type\": \"territories\", \"id\": \"CAN\" },");
            sb.AppendLine("          { \"type\": \"territories\", \"id\": \"... (175 territories)\" }");
            sb.AppendLine("        ]");
            sb.AppendLine("      },");
            sb.AppendLine("      \"inAppPurchase\": {");
            sb.AppendLine("        \"data\": {");
            sb.AppendLine("          \"type\": \"inAppPurchases\",");
            sb.AppendLine($"          \"id\": \"{iapIdStr}\"");
            sb.AppendLine("        }");
            sb.AppendLine("      }");
            sb.AppendLine("    }");
            sb.AppendLine("  }");
            sb.AppendLine("}");
            sb.AppendLine();
            sb.AppendLine("// ─── Step 5: POST /v1/inAppPurchaseAppStoreReviewScreenshots (Screenshot Reservation & Upload) ───");
            sb.AppendLine("{");
            sb.AppendLine("  \"data\": {");
            sb.AppendLine("    \"type\": \"inAppPurchaseAppStoreReviewScreenshots\",");
            sb.AppendLine("    \"attributes\": {");
            sb.AppendLine($"      \"fileName\": \"{(!string.IsNullOrEmpty(_reviewScreenshotPath) ? Path.GetFileName(_reviewScreenshotPath) : "shop_review_screenshot.png")}\",");
            sb.AppendLine("      \"fileSize\": 123456");
            sb.AppendLine("    },");
            sb.AppendLine("    \"relationships\": {");
            sb.AppendLine("      \"inAppPurchaseV2\": {");
            sb.AppendLine("        \"data\": {");
            sb.AppendLine("          \"type\": \"inAppPurchases\",");
            sb.AppendLine($"          \"id\": \"{iapIdStr}\"");
            sb.AppendLine("        }");
            sb.AppendLine("      }");
            sb.AppendLine("    }");
            sb.AppendLine("  }");
            sb.AppendLine("}");

            return sb.ToString();
        }

        // ─────────────────────────────────────────────────────────────────────
        // Authentication & App ID Discovery
        // ─────────────────────────────────────────────────────────────────────

        public async Task<string> ObtainAccessTokenAsync()
        {
            if (_authMode == AuthMode.DirectBearerToken)
            {
                if (string.IsNullOrEmpty(_directAccessToken))
                {
                    AppendLog("[Error] Direct Bearer JWT token is empty.");
                    return "";
                }
                return _directAccessToken.Trim();
            }

            if (!string.IsNullOrEmpty(_cachedJwtToken) && DateTime.UtcNow < _cachedJwtExpiryUtc)
            {
                return _cachedJwtToken;
            }

            try
            {
                return GenerateAppStoreConnectJwt();
            }
            catch (Exception ex)
            {
                AppendLog($"[Auth Error] Failed to generate App Store Connect JWT: {ex.Message}");
                return "";
            }
        }

        private string GenerateAppStoreConnectJwt()
        {
            if (string.IsNullOrEmpty(_issuerId))
            {
                throw new InvalidOperationException("Issuer ID (UUID) is required.");
            }
            if (string.IsNullOrEmpty(_keyId))
            {
                throw new InvalidOperationException("Key ID (10 characters) is required.");
            }
            if (string.IsNullOrEmpty(_p8KeyPath) || !File.Exists(_p8KeyPath))
            {
                throw new FileNotFoundException($"AuthKey .p8 private key file not found at: {_p8KeyPath}");
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long exp = now + 1140; // 19 minutes (Apple max is 20m)

            string headerJson = $"{{\"alg\":\"ES256\",\"kid\":\"{_keyId.Trim()}\",\"typ\":\"JWT\"}}";
            string payloadJson = $"{{\"iss\":\"{_issuerId.Trim()}\",\"iat\":{now},\"exp\":{exp},\"aud\":\"appstoreconnect-v1\"}}";

            string headerB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
            string payloadB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
            string unsignedToken = $"{headerB64}.{payloadB64}";
            byte[] unsignedBytes = Encoding.UTF8.GetBytes(unsignedToken);

            byte[] signatureBytes = SignJwtData(unsignedBytes, _p8KeyPath);

            byte[] ieeeSignature = ConvertDerToIeeeP1363(signatureBytes);
            string sigB64 = Base64UrlEncode(ieeeSignature);

            _cachedJwtToken = $"{unsignedToken}.{sigB64}";
            _cachedJwtExpiryUtc = DateTime.UtcNow.AddSeconds(1100);
            return _cachedJwtToken;
        }

        private static byte[] SignJwtData(byte[] unsignedBytes, string p8KeyPath)
        {
            // Primary strategy: /usr/bin/openssl (macOS/Unix standard, bypasses Mono's unimplemented ECDsa)
            string opensslPath = "/usr/bin/openssl";
            if (!File.Exists(opensslPath))
            {
                opensslPath = "openssl";
            }

            try
            {
                return SignWithOpenSsl(opensslPath, p8KeyPath, unsignedBytes);
            }
            catch (Exception opensslEx)
            {
                // Secondary strategy: Managed ECDsa (for environments with full runtime ECDsa support, e.g. Windows CNG / .NET Core)
                try
                {
                    string p8Content = File.ReadAllText(p8KeyPath);
                    byte[] keyBytes = ExtractPrivateKeyBytes(p8Content);
                    using (ECDsa ecdsa = ECDsa.Create())
                    {
                        ecdsa.ImportPkcs8PrivateKey(keyBytes, out _);
                        return ecdsa.SignData(unsignedBytes, HashAlgorithmName.SHA256);
                    }
                }
                catch (Exception managedEx)
                {
                    throw new InvalidOperationException(
                        $"Failed to sign JWT with openssl ({opensslEx.Message}) and managed ECDsa ({managedEx.Message}). Ensure openssl is installed or paste a Direct Bearer JWT token in the authentication settings.");
                }
            }
        }

        private static byte[] SignWithOpenSsl(string opensslExecutable, string p8KeyPath, byte[] unsignedBytes)
        {
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = opensslExecutable,
                Arguments = $"dgst -sha256 -sign \"{p8KeyPath}\"",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using (Process proc = new Process { StartInfo = psi })
            {
                proc.Start();
                using (Stream stdin = proc.StandardInput.BaseStream)
                {
                    stdin.Write(unsignedBytes, 0, unsignedBytes.Length);
                    stdin.Flush();
                }

                using (MemoryStream ms = new MemoryStream())
                {
                    proc.StandardOutput.BaseStream.CopyTo(ms);
                    string error = proc.StandardError.ReadToEnd();
                    proc.WaitForExit();

                    if (proc.ExitCode != 0)
                    {
                        throw new InvalidOperationException($"openssl dgst exited with code {proc.ExitCode}: {error}");
                    }

                    return ms.ToArray();
                }
            }
        }

        public async Task TestAuthenticationAndFetchAppIdAsync()
        {
            if (string.IsNullOrEmpty(_bundleId))
            {
                AppendLog("[Error] iOS Bundle Identifier is required to look up Apple App ID.");
                return;
            }

            _isBusy = true;
            Repaint();

            try
            {
                string token = await ObtainAccessTokenAsync();
                if (string.IsNullOrEmpty(token))
                {
                    return;
                }

                string url = $"{AppleApiV1BaseUrl}/apps?filter[bundleId]={Uri.EscapeDataString(_bundleId.Trim())}";
                AppendLog($"Testing Auth & querying App ID: GET {url}");

                using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    HttpResponseMessage response = await SharedHttpClient.SendAsync(request);
                    string responseBody = await response.Content.ReadAsStringAsync();

                    if (!response.IsSuccessStatusCode)
                    {
                        string err = ExtractAppStoreError(responseBody);
                        AppendLog($"[HTTP {(int)response.StatusCode}] Failed to query app: {err}");
                        return;
                    }

                    List<string> appObjects = ExtractJsonObjectsInArray(responseBody, "data");
                    if (appObjects.Count == 0)
                    {
                        AppendLog($"[Warning] No app found in App Store Connect matching bundleId '{_bundleId}'. Ensure your App is registered in App Store Connect.");
                        return;
                    }

                    string firstApp = appObjects[0];
                    string discoveredId = ExtractFirstStringRegex(firstApp, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                    string appName = ExtractFirstStringRegex(firstApp, "\"name\"\\s*:\\s*\"([^\"]+)\"");

                    if (!string.IsNullOrEmpty(discoveredId))
                    {
                        _appleAppId = discoveredId;
                        SavePreferences();
                        AppendLog($"[Auth Success] Connected to App Store Connect! App '{appName}' found with Apple App ID: '{_appleAppId}'.");
                    }
                    else
                    {
                        AppendLog("[Warning] Response received but could not extract numeric app id from JSON payload.");
                    }
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[Error] {ex.Message}");
            }
            finally
            {
                _isBusy = false;
                Repaint();
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        // Remote Product Synchronization & Check
        // ─────────────────────────────────────────────────────────────────────

        public async Task FetchRemoteProductsAsync()
        {
            if (string.IsNullOrEmpty(_appleAppId))
            {
                await TestAuthenticationAndFetchAppIdAsync();
                if (string.IsNullOrEmpty(_appleAppId))
                {
                    AppendLog("[Error] Apple Numeric App ID is required. Please check your Bundle ID and generate credentials.");
                    return;
                }
            }

            _isBusy = true;
            Repaint();

            try
            {
                string token = await ObtainAccessTokenAsync();
                if (string.IsNullOrEmpty(token))
                {
                    return;
                }

                string url = $"{AppleApiV1BaseUrl}/apps/{Uri.EscapeDataString(_appleAppId.Trim())}/inAppPurchasesV2?include=inAppPurchaseLocalizations&limit=200";
                AppendLog($"Querying existing Apple IAPs: GET {url}");

                using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    HttpResponseMessage response = await SharedHttpClient.SendAsync(request);
                    string responseBody = await response.Content.ReadAsStringAsync();

                    if (!response.IsSuccessStatusCode)
                    {
                        string err = ExtractAppStoreError(responseBody);
                        AppendLog($"[HTTP {(int)response.StatusCode}] Failed to query inAppPurchasesV2: {err}");
                        return;
                    }

                    List<string> iapObjects = ExtractJsonObjectsInArray(responseBody, "data");
                    List<string> locObjects = ExtractJsonObjectsInArray(responseBody, "included");

                    int existingCount = 0;

                    for (int i = 0; i < _entries.Count; i++)
                    {
                        AppleIAPReviewEntry entry = _entries[i];
                        string matchedIapId = "";
                        string matchedState = "";

                        for (int j = 0; j < iapObjects.Count; j++)
                        {
                            string obj = iapObjects[j];
                            string remoteSku = ExtractFirstStringRegex(obj, "\"productId\"\\s*:\\s*\"([^\"]+)\"");
                            if (string.Equals(remoteSku, entry.productId, StringComparison.OrdinalIgnoreCase))
                            {
                                matchedIapId = ExtractFirstStringRegex(obj, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                                matchedState = ExtractFirstStringRegex(obj, "\"state\"\\s*:\\s*\"([^\"]+)\"");
                                break;
                            }
                        }

                        if (!string.IsNullOrEmpty(matchedIapId))
                        {
                            entry.remoteIapId = matchedIapId;
                            if (!string.IsNullOrEmpty(matchedState))
                            {
                                entry.state = matchedState;
                            }
                            entry.syncStatus = RemoteSyncStatus.ExistsOnAppStore;
                            entry.statusMessage = $"Exists on Apple (ID: {matchedIapId})";
                            existingCount++;

                            // Match localization ID if present in included
                            for (int k = 0; k < locObjects.Count; k++)
                            {
                                string locObj = locObjects[k];
                                string locType = ExtractFirstStringRegex(locObj, "\"type\"\\s*:\\s*\"([^\"]+)\"");
                                if (locType == "inAppPurchaseLocalizations")
                                {
                                    string locIapRelId = ExtractFirstStringRegex(locObj, "\"inAppPurchaseV2\"[\\s\\S]*?\"id\"\\s*:\\s*\"([^\"]+)\"");
                                    string locLocale = ExtractFirstStringRegex(locObj, "\"locale\"\\s*:\\s*\"([^\"]+)\"");
                                    if (locIapRelId == matchedIapId && (string.IsNullOrEmpty(locLocale) || locLocale == entry.locale))
                                    {
                                        entry.remoteLocId = ExtractFirstStringRegex(locObj, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                                        break;
                                    }
                                }
                            }
                        }
                        else
                        {
                            entry.remoteIapId = "";
                            entry.remoteLocId = "";
                            entry.syncStatus = RemoteSyncStatus.NewOnAppStore;
                            entry.statusMessage = "New (Will Create)";
                        }
                    }

                    AppendLog($"[Remote Sync Complete] {existingCount}/{_entries.Count} local IAP items already exist on App Store Connect.");
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[Error] {ex.Message}");
            }
            finally
            {
                _isBusy = false;
                Repaint();
            }
        }

        public async Task CheckSingleProductAsync(AppleIAPReviewEntry entry)
        {
            if (string.IsNullOrEmpty(_appleAppId))
            {
                await TestAuthenticationAndFetchAppIdAsync();
                if (string.IsNullOrEmpty(_appleAppId))
                {
                    entry.syncStatus = RemoteSyncStatus.Error;
                    entry.statusMessage = "Missing Apple App ID";
                    return;
                }
            }

            _isBusy = true;
            entry.syncStatus = RemoteSyncStatus.Checking;
            Repaint();

            try
            {
                string token = await ObtainAccessTokenAsync();
                if (string.IsNullOrEmpty(token))
                {
                    entry.syncStatus = RemoteSyncStatus.Error;
                    entry.statusMessage = "Missing auth token";
                    return;
                }

                string url = $"{AppleApiV1BaseUrl}/apps/{Uri.EscapeDataString(_appleAppId.Trim())}/inAppPurchasesV2?filter[productId]={Uri.EscapeDataString(entry.productId.Trim())}&include=inAppPurchaseLocalizations";
                AppendLog($"Checking product '{entry.productId}': GET {url}");

                using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    HttpResponseMessage response = await SharedHttpClient.SendAsync(request);
                    string responseBody = await response.Content.ReadAsStringAsync();

                    if (!response.IsSuccessStatusCode)
                    {
                        string err = ExtractAppStoreError(responseBody);
                        entry.syncStatus = RemoteSyncStatus.Error;
                        entry.statusMessage = err;
                        AppendLog($"[HTTP {(int)response.StatusCode}] Check failed for '{entry.productId}': {err}");
                        return;
                    }

                    List<string> iapObjects = ExtractJsonObjectsInArray(responseBody, "data");
                    if (iapObjects.Count > 0)
                    {
                        string firstObj = iapObjects[0];
                        entry.remoteIapId = ExtractFirstStringRegex(firstObj, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                        string remoteState = ExtractFirstStringRegex(firstObj, "\"state\"\\s*:\\s*\"([^\"]+)\"");
                        if (!string.IsNullOrEmpty(remoteState))
                        {
                            entry.state = remoteState;
                        }

                        List<string> locObjects = ExtractJsonObjectsInArray(responseBody, "included");
                        if (locObjects.Count > 0)
                        {
                            entry.remoteLocId = ExtractFirstStringRegex(locObjects[0], "\"id\"\\s*:\\s*\"([^\"]+)\"");
                        }

                        entry.syncStatus = RemoteSyncStatus.ExistsOnAppStore;
                        entry.statusMessage = $"Exists on Apple (ID: {entry.remoteIapId})";
                        AppendLog($"Found product '{entry.productId}' on App Store Connect (IAP ID: {entry.remoteIapId}).");
                    }
                    else
                    {
                        entry.remoteIapId = "";
                        entry.remoteLocId = "";
                        entry.syncStatus = RemoteSyncStatus.NewOnAppStore;
                        entry.statusMessage = "New (Will Create)";
                        AppendLog($"Product '{entry.productId}' not found on App Store Connect (Status: New).");
                    }
                }
            }
            catch (Exception ex)
            {
                entry.syncStatus = RemoteSyncStatus.Error;
                entry.statusMessage = ex.Message;
                AppendLog($"[Error] {ex.Message}");
            }
            finally
            {
                _isBusy = false;
                Repaint();
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        // Publishing Implementation (Create IAP + Localizations + Price Schedule)
        // ─────────────────────────────────────────────────────────────────────

        public async Task PublishSelectedProductsAsync()
        {
            if (string.IsNullOrEmpty(_appleAppId))
            {
                await TestAuthenticationAndFetchAppIdAsync();
                if (string.IsNullOrEmpty(_appleAppId))
                {
                    AppendLog("[Error] Cannot publish: Apple Numeric App ID could not be determined.");
                    return;
                }
            }

            int selectedCount = CountSelected();
            if (selectedCount == 0)
            {
                AppendLog("[Info] No IAP items selected for publish.");
                return;
            }

            _isBusy = true;
            Repaint();

            int successCount = 0;
            int failedCount = 0;

            try
            {
                string token = await ObtainAccessTokenAsync();
                if (string.IsNullOrEmpty(token))
                {
                    return;
                }

                for (int i = 0; i < _entries.Count; i++)
                {
                    AppleIAPReviewEntry entry = _entries[i];
                    if (!entry.selected)
                    {
                        continue;
                    }

                    string validation = ValidateEntry(entry);
                    if (!string.IsNullOrEmpty(validation))
                    {
                        entry.syncStatus = RemoteSyncStatus.Error;
                        entry.statusMessage = validation;
                        AppendLog($"[Validation Skipped] '{entry.productId}': {validation}");
                        failedCount++;
                        continue;
                    }

                    entry.syncStatus = RemoteSyncStatus.Checking;
                    entry.statusMessage = "Publishing...";
                    Repaint();

                    bool success = await PublishSingleProductInternalAsync(entry, token);
                    if (success)
                    {
                        successCount++;
                    }
                    else
                    {
                        failedCount++;
                    }

                    Repaint();
                    await Task.Delay(250); // Respect Apple API rate limit
                }

                AppendLog($"[Publish Finished] Finished publishing: {successCount} succeeded, {failedCount} failed.");
            }
            catch (Exception ex)
            {
                AppendLog($"[Critical Publish Error] {ex.Message}");
            }
            finally
            {
                _isBusy = false;
                Repaint();
            }
        }

        public async Task PublishSingleProductAsync(AppleIAPReviewEntry entry)
        {
            string validation = ValidateEntry(entry);
            if (!string.IsNullOrEmpty(validation))
            {
                entry.syncStatus = RemoteSyncStatus.Error;
                entry.statusMessage = validation;
                AppendLog($"[Validation Error] '{entry.productId}': {validation}");
                return;
            }

            if (string.IsNullOrEmpty(_appleAppId))
            {
                await TestAuthenticationAndFetchAppIdAsync();
                if (string.IsNullOrEmpty(_appleAppId))
                {
                    entry.syncStatus = RemoteSyncStatus.Error;
                    entry.statusMessage = "Missing Apple App ID";
                    return;
                }
            }

            _isBusy = true;
            entry.syncStatus = RemoteSyncStatus.Checking;
            entry.statusMessage = "Publishing...";
            Repaint();

            try
            {
                string token = await ObtainAccessTokenAsync();
                if (string.IsNullOrEmpty(token))
                {
                    entry.syncStatus = RemoteSyncStatus.Error;
                    entry.statusMessage = "Auth failed";
                    return;
                }

                await PublishSingleProductInternalAsync(entry, token);
            }
            catch (Exception ex)
            {
                entry.syncStatus = RemoteSyncStatus.Error;
                entry.statusMessage = ex.Message;
                AppendLog($"[Error] {ex.Message}");
            }
            finally
            {
                _isBusy = false;
                Repaint();
            }
        }

        private async Task<bool> PublishSingleProductInternalAsync(AppleIAPReviewEntry entry, string token)
        {
            // ─────────────────────────────────────────────────────────────────
            // Step 1: Create or Lookup In-App Purchase (inAppPurchasesV2)
            // ─────────────────────────────────────────────────────────────────
            if (string.IsNullOrEmpty(entry.remoteIapId))
            {
                string typeStr = entry.isConsumable ? "CONSUMABLE" : "NON_CONSUMABLE";
                string reviewNoteAttr = !string.IsNullOrEmpty(_reviewNote) ? $",\"reviewNote\":\"{EscapeJson(_reviewNote)}\"" : "";
                string createJson = $"{{\"data\":{{\"type\":\"inAppPurchases\",\"attributes\":{{\"name\":\"{EscapeJson(entry.referenceName)}\",\"productId\":\"{EscapeJson(entry.productId)}\",\"inAppPurchaseType\":\"{typeStr}\"{reviewNoteAttr}}},\"relationships\":{{\"app\":{{\"data\":{{\"type\":\"apps\",\"id\":\"{_appleAppId}\"}}}}}}}}}}";

                string postUrl = $"{AppleApiV2BaseUrl}/inAppPurchases";
                AppendLog($"Creating IAP '{entry.productId}': POST {postUrl}");

                using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, postUrl))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    req.Content = new StringContent(createJson, Encoding.UTF8, "application/json");
                    HttpResponseMessage res = await SharedHttpClient.SendAsync(req);
                    string resBody = await res.Content.ReadAsStringAsync();

                    if (res.IsSuccessStatusCode)
                    {
                        entry.remoteIapId = ExtractFirstStringRegex(resBody, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                        AppendLog($"[Success] Created IAP '{entry.productId}' with Apple ID: '{entry.remoteIapId}'.");
                    }
                    else if ((int)res.StatusCode == 409)
                    {
                        AppendLog($"[Info] Product '{entry.productId}' already exists on Apple (409 Conflict). Resolving remote IAP ID...");
                        string lookupUrl = $"{AppleApiV1BaseUrl}/apps/{_appleAppId}/inAppPurchasesV2?filter[productId]={Uri.EscapeDataString(entry.productId)}";
                        using (HttpRequestMessage lookupReq = new HttpRequestMessage(HttpMethod.Get, lookupUrl))
                        {
                            lookupReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                            HttpResponseMessage lookupRes = await SharedHttpClient.SendAsync(lookupReq);
                            string lookupBody = await lookupRes.Content.ReadAsStringAsync();
                            entry.remoteIapId = ExtractFirstStringRegex(lookupBody, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                        }
                    }
                    else
                    {
                        string err = ExtractAppStoreError(resBody);
                        entry.syncStatus = RemoteSyncStatus.Error;
                        entry.statusMessage = $"Create IAP failed: {err}";
                        AppendLog($"[HTTP {(int)res.StatusCode}] Failed to create '{entry.productId}': {err}");
                        return false;
                    }
                }
            }

            if (string.IsNullOrEmpty(entry.remoteIapId))
            {
                entry.syncStatus = RemoteSyncStatus.Error;
                entry.statusMessage = "Could not obtain remote IAP ID";
                return false;
            }

            // ─────────────────────────────────────────────────────────────────
            // Step 2: Configure / Update Localization (inAppPurchaseLocalizations)
            // ─────────────────────────────────────────────────────────────────
            bool locSuccess = await SetOrUpdateLocalizationAsync(entry, token);
            if (!locSuccess)
            {
                return false;
            }

            // ─────────────────────────────────────────────────────────────────
            // Step 3: Match Price Point & Configure Price Schedule
            // ─────────────────────────────────────────────────────────────────
            bool priceSuccess = await SetPriceScheduleAsync(entry, token);
            if (!priceSuccess)
            {
                return false;
            }

            // ─────────────────────────────────────────────────────────────────
            // Step 4: Configure Availability (inAppPurchaseAvailabilities)
            // ─────────────────────────────────────────────────────────────────
            bool availSuccess = await SetAvailabilityAsync(entry, token);
            if (!availSuccess)
            {
                return false;
            }

            // ─────────────────────────────────────────────────────────────────
            // Step 5: Upload Review Screenshot (inAppPurchaseAppStoreReviewScreenshots)
            // ─────────────────────────────────────────────────────────────────
            if (!string.IsNullOrEmpty(_reviewScreenshotPath) && File.Exists(_reviewScreenshotPath))
            {
                await UploadReviewScreenshotAsync(entry, token);
            }
            else
            {
                AppendLog($"[Info] No review screenshot specified for '{entry.productId}'. (Upload via UI or select a file above before review submission).");
            }

            entry.syncStatus = RemoteSyncStatus.PublishedSuccess;
            entry.statusMessage = "Published OK";
            AppendLog($"[Published Successfully] '{entry.productId}' is live and configured on App Store Connect (IAP ID: {entry.remoteIapId}).");
            return true;
        }

        private async Task<bool> SetOrUpdateLocalizationAsync(AppleIAPReviewEntry entry, string token)
        {
            string locPostUrl = $"{AppleApiV1BaseUrl}/inAppPurchaseLocalizations";
            string locPostJson = $"{{\"data\":{{\"type\":\"inAppPurchaseLocalizations\",\"attributes\":{{\"name\":\"{EscapeJson(entry.displayName)}\",\"description\":\"{EscapeJson(entry.description)}\",\"locale\":\"{EscapeJson(entry.locale)}\"}},\"relationships\":{{\"inAppPurchaseV2\":{{\"data\":{{\"type\":\"inAppPurchases\",\"id\":\"{entry.remoteIapId}\"}}}}}}}}}}";

            if (string.IsNullOrEmpty(entry.remoteLocId))
            {
                AppendLog($"Adding localization '{entry.locale}' for '{entry.productId}': POST {locPostUrl}");
                using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, locPostUrl))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    req.Content = new StringContent(locPostJson, Encoding.UTF8, "application/json");
                    HttpResponseMessage res = await SharedHttpClient.SendAsync(req);
                    string resBody = await res.Content.ReadAsStringAsync();

                    if (res.IsSuccessStatusCode)
                    {
                        entry.remoteLocId = ExtractFirstStringRegex(resBody, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                        AppendLog($"[Success] Added localization for '{entry.productId}' (Loc ID: {entry.remoteLocId}).");
                        return true;
                    }

                    if ((int)res.StatusCode == 409)
                    {
                        // Localization exists, look up ID
                        string listLocUrl = $"{AppleApiV2BaseUrl}/inAppPurchases/{entry.remoteIapId}/inAppPurchaseLocalizations";
                        using (HttpRequestMessage lookupReq = new HttpRequestMessage(HttpMethod.Get, listLocUrl))
                        {
                            lookupReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                            HttpResponseMessage lookupRes = await SharedHttpClient.SendAsync(lookupReq);
                            string lookupBody = await lookupRes.Content.ReadAsStringAsync();
                            entry.remoteLocId = ExtractFirstStringRegex(lookupBody, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                        }
                    }
                    else
                    {
                        string err = ExtractAppStoreError(resBody);
                        entry.syncStatus = RemoteSyncStatus.Error;
                        entry.statusMessage = $"Localization failed: {err}";
                        AppendLog($"[HTTP {(int)res.StatusCode}] Localization failed for '{entry.productId}': {err}");
                        return false;
                    }
                }
            }

            // If we have remoteLocId, update it via PATCH
            if (!string.IsNullOrEmpty(entry.remoteLocId))
            {
                string patchUrl = $"{AppleApiV1BaseUrl}/inAppPurchaseLocalizations/{entry.remoteLocId}";
                string patchJson = $"{{\"data\":{{\"type\":\"inAppPurchaseLocalizations\",\"id\":\"{entry.remoteLocId}\",\"attributes\":{{\"name\":\"{EscapeJson(entry.displayName)}\",\"description\":\"{EscapeJson(entry.description)}\"}}}}}}";

                AppendLog($"Updating localization for '{entry.productId}': PATCH {patchUrl}");
                using (HttpRequestMessage patchReq = new HttpRequestMessage(new HttpMethod("PATCH"), patchUrl))
                {
                    patchReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    patchReq.Content = new StringContent(patchJson, Encoding.UTF8, "application/json");
                    HttpResponseMessage patchRes = await SharedHttpClient.SendAsync(patchReq);
                    string patchBody = await patchRes.Content.ReadAsStringAsync();

                    if (!patchRes.IsSuccessStatusCode)
                    {
                        string err = ExtractAppStoreError(patchBody);
                        entry.syncStatus = RemoteSyncStatus.Error;
                        entry.statusMessage = $"Localization update failed: {err}";
                        AppendLog($"[HTTP {(int)patchRes.StatusCode}] Localization patch failed: {err}");
                        return false;
                    }
                    AppendLog($"[Success] Updated localization for '{entry.productId}'.");
                }
            }

            return true;
        }

        private async Task<bool> SetPriceScheduleAsync(AppleIAPReviewEntry entry, string token)
        {
            // Query available price points for this IAP
            string ppUrl = $"{AppleApiV2BaseUrl}/inAppPurchases/{entry.remoteIapId}/pricePoints?filter[territory]={_baseTerritory}&limit=8000";
            AppendLog($"Querying price points for territory {_baseTerritory}: GET {ppUrl}");

            string matchedPricePointId = "";

            using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, ppUrl))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                HttpResponseMessage res = await SharedHttpClient.SendAsync(req);
                string resBody = await res.Content.ReadAsStringAsync();

                if (!res.IsSuccessStatusCode)
                {
                    string err = ExtractAppStoreError(resBody);
                    entry.syncStatus = RemoteSyncStatus.Error;
                    entry.statusMessage = $"Price points lookup failed: {err}";
                    AppendLog($"[HTTP {(int)res.StatusCode}] Could not fetch price points: {err}");
                    return false;
                }

                List<string> ppObjects = ExtractJsonObjectsInArray(resBody, "data");
                float bestDiff = float.MaxValue;

                for (int i = 0; i < ppObjects.Count; i++)
                {
                    string obj = ppObjects[i];
                    string priceStr = ExtractFirstStringRegex(obj, "\"customerPrice\"\\s*:\\s*\"([^\"]+)\"");
                    if (float.TryParse(priceStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedPrice))
                    {
                        float diff = Mathf.Abs(parsedPrice - entry.priceUsd);
                        if (diff < bestDiff)
                        {
                            bestDiff = diff;
                            matchedPricePointId = ExtractFirstStringRegex(obj, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                            if (diff < 0.005f)
                            {
                                break;
                            }
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(matchedPricePointId))
            {
                entry.syncStatus = RemoteSyncStatus.Error;
                entry.statusMessage = $"No matching Apple price point found for ${entry.priceUsd:F2}";
                AppendLog($"[Error] Could not find an Apple price point matching ${entry.priceUsd:F2} in territory {_baseTerritory}.");
                return false;
            }

            // Post Price Schedule
            string schedUrl = $"{AppleApiV1BaseUrl}/inAppPurchasePriceSchedules";
            string tempPriceId = "${temp-price-1}";
            string schedJson = $"{{\"data\": {{\"type\": \"inAppPurchasePriceSchedules\", \"relationships\": {{\"inAppPurchase\": {{\"data\": {{\"type\": \"inAppPurchases\", \"id\": \"{entry.remoteIapId}\"}}}}, \"baseTerritory\": {{\"data\": {{\"type\": \"territories\", \"id\": \"{_baseTerritory}\"}}}}, \"manualPrices\": {{\"data\": [{{\"type\": \"inAppPurchasePrices\", \"id\": \"{tempPriceId}\"}}]}}}}}}, \"included\": [{{\"type\": \"inAppPurchasePrices\", \"id\": \"{tempPriceId}\", \"attributes\": {{\"startDate\": null}}, \"relationships\": {{\"inAppPurchasePricePoint\": {{\"data\": {{\"type\": \"inAppPurchasePricePoints\", \"id\": \"{matchedPricePointId}\"}}}}}}}}]}}";

            AppendLog($"Assigning Price Schedule (${entry.priceUsd:F2}, Point: {matchedPricePointId}): POST {schedUrl}");

            using (HttpRequestMessage schedReq = new HttpRequestMessage(HttpMethod.Post, schedUrl))
            {
                schedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                schedReq.Content = new StringContent(schedJson, Encoding.UTF8, "application/json");
                HttpResponseMessage schedRes = await SharedHttpClient.SendAsync(schedReq);
                string schedBody = await schedRes.Content.ReadAsStringAsync();

                if (!schedRes.IsSuccessStatusCode)
                {
                    string err = ExtractAppStoreError(schedBody);
                    entry.syncStatus = RemoteSyncStatus.Error;
                    entry.statusMessage = $"Price schedule failed: {err}";
                    AppendLog($"[HTTP {(int)schedRes.StatusCode}] Price schedule failed for '{entry.productId}': {err}");
                    return false;
                }

                AppendLog($"[Success] Assigned price schedule for '{entry.productId}' (${entry.priceUsd:F2} USD with automated worldwide conversion).");
            }

            return true;
        }

        private async Task<List<string>> EnsureTerritoriesAsync(string token)
        {
            if (_cachedTerritoryIds != null && _cachedTerritoryIds.Count > 0)
            {
                return _cachedTerritoryIds;
            }

            _cachedTerritoryIds = new List<string>();
            try
            {
                string url = $"{AppleApiV1BaseUrl}/territories?limit=200";
                using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    HttpResponseMessage res = await SharedHttpClient.SendAsync(req);
                    string body = await res.Content.ReadAsStringAsync();
                    if (res.IsSuccessStatusCode)
                    {
                        List<string> items = ExtractJsonObjectsInArray(body, "data");
                        for (int i = 0; i < items.Count; i++)
                        {
                            string id = ExtractFirstStringRegex(items[i], "\"id\"\\s*:\\s*\"([^\"]+)\"");
                            if (!string.IsNullOrEmpty(id) && !_cachedTerritoryIds.Contains(id))
                            {
                                _cachedTerritoryIds.Add(id);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[Warning] Failed to fetch territories from App Store Connect: {ex.Message}. Using fallback list.");
            }

            if (_cachedTerritoryIds.Count == 0)
            {
                _cachedTerritoryIds.AddRange(new[] {
                    "USA", "CAN", "GBR", "AUS", "DEU", "FRA", "JPN", "KOR", "VNM", "SGP",
                    "TWN", "HKG", "THA", "IDN", "MYS", "PHL", "IND", "BRA", "MEX", "ITA",
                    "ESP", "NLD", "SWE", "NOR", "DNK", "FIN", "CHE", "AUT", "POL", "NZL"
                });
            }

            return _cachedTerritoryIds;
        }

        private async Task<bool> SetAvailabilityAsync(AppleIAPReviewEntry entry, string token)
        {
            List<string> territories = await EnsureTerritoriesAsync(token);

            StringBuilder sbTerritories = new StringBuilder();
            for (int i = 0; i < territories.Count; i++)
            {
                if (i > 0) sbTerritories.Append(",");
                sbTerritories.Append($"{{\"type\":\"territories\",\"id\":\"{territories[i]}\"}}");
            }

            string postUrl = $"{AppleApiV1BaseUrl}/inAppPurchaseAvailabilities";
            string postJson = $"{{\"data\":{{\"type\":\"inAppPurchaseAvailabilities\",\"attributes\":{{\"availableInNewTerritories\":true}},\"relationships\":{{\"availableTerritories\":{{\"data\":[{sbTerritories}]}},\"inAppPurchase\":{{\"data\":{{\"type\":\"inAppPurchases\",\"id\":\"{entry.remoteIapId}\"}}}}}}}}}}";

            AppendLog($"Configuring Availability for '{entry.productId}': POST {postUrl}");

            using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, postUrl))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Content = new StringContent(postJson, Encoding.UTF8, "application/json");
                HttpResponseMessage res = await SharedHttpClient.SendAsync(req);
                string resBody = await res.Content.ReadAsStringAsync();

                if (res.IsSuccessStatusCode)
                {
                    AppendLog($"[Success] Set availability for '{entry.productId}' across {territories.Count} territories (available in new territories: true).");
                    return true;
                }

                if ((int)res.StatusCode == 409)
                {
                    AppendLog($"[Info] Availability for '{entry.productId}' is already configured on App Store Connect (409 Conflict).");
                    return true;
                }

                string err = ExtractAppStoreError(resBody);
                AppendLog($"[HTTP {(int)res.StatusCode}] Availability configuration failed for '{entry.productId}': {err}");
                entry.syncStatus = RemoteSyncStatus.Error;
                entry.statusMessage = $"Availability failed: {err}";
                return false;
            }
        }

        private async Task<bool> UploadReviewScreenshotAsync(AppleIAPReviewEntry entry, string token)
        {
            if (string.IsNullOrEmpty(_reviewScreenshotPath) || !File.Exists(_reviewScreenshotPath))
            {
                return true;
            }

            byte[] fileBytes;
            try
            {
                fileBytes = File.ReadAllBytes(_reviewScreenshotPath);
            }
            catch (Exception ex)
            {
                AppendLog($"[Error] Could not read screenshot file '{_reviewScreenshotPath}': {ex.Message}");
                return false;
            }

            string fileName = Path.GetFileName(_reviewScreenshotPath);

            // Step 1: Reserve screenshot slot via POST /v1/inAppPurchaseAppStoreReviewScreenshots
            string postUrl = $"{AppleApiV1BaseUrl}/inAppPurchaseAppStoreReviewScreenshots";
            string postJson = $"{{\"data\":{{\"type\":\"inAppPurchaseAppStoreReviewScreenshots\",\"attributes\":{{\"fileName\":\"{EscapeJson(fileName)}\",\"fileSize\":{fileBytes.Length}}},\"relationships\":{{\"inAppPurchaseV2\":{{\"data\":{{\"type\":\"inAppPurchases\",\"id\":\"{entry.remoteIapId}\"}}}}}}}}}}";

            AppendLog($"Reserving Review Screenshot for '{entry.productId}': POST {postUrl}");

            string screenshotId = "";
            string resBody = "";

            using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, postUrl))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Content = new StringContent(postJson, Encoding.UTF8, "application/json");
                HttpResponseMessage res = await SharedHttpClient.SendAsync(req);
                resBody = await res.Content.ReadAsStringAsync();

                if (res.IsSuccessStatusCode)
                {
                    screenshotId = ExtractFirstStringRegex(resBody, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                }
                else if ((int)res.StatusCode == 409)
                {
                    AppendLog($"[Info] Existing review screenshot found for '{entry.productId}' (409 Conflict). Fetching existing screenshot to replace...");
                    string getSsUrl = $"{AppleApiV2BaseUrl}/inAppPurchases/{entry.remoteIapId}/appStoreReviewScreenshot";
                    string existingScreenshotId = "";
                    using (HttpRequestMessage getReq = new HttpRequestMessage(HttpMethod.Get, getSsUrl))
                    {
                        getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        HttpResponseMessage getRes = await SharedHttpClient.SendAsync(getReq);
                        string getBody = await getRes.Content.ReadAsStringAsync();
                        if (getRes.IsSuccessStatusCode)
                        {
                            existingScreenshotId = ExtractFirstStringRegex(getBody, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                        }
                    }

                    if (!string.IsNullOrEmpty(existingScreenshotId))
                    {
                        AppendLog($"Deleting existing review screenshot '{existingScreenshotId}' for '{entry.productId}'...");
                        string delUrl = $"{AppleApiV1BaseUrl}/inAppPurchaseAppStoreReviewScreenshots/{existingScreenshotId}";
                        using (HttpRequestMessage delReq = new HttpRequestMessage(HttpMethod.Delete, delUrl))
                        {
                            delReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                            HttpResponseMessage delRes = await SharedHttpClient.SendAsync(delReq);
                            if (!delRes.IsSuccessStatusCode && (int)delRes.StatusCode != 404)
                            {
                                string delBody = await delRes.Content.ReadAsStringAsync();
                                AppendLog($"[Warning] Failed to delete existing screenshot '{existingScreenshotId}': {ExtractAppStoreError(delBody)}");
                            }
                            else
                            {
                                AppendLog($"[Success] Deleted old review screenshot '{existingScreenshotId}'. Reserving new screenshot slot...");
                            }
                        }

                        await Task.Delay(500); // Give Apple backend a moment to process deletion

                        // Retry reserving new screenshot slot
                        using (HttpRequestMessage retryReq = new HttpRequestMessage(HttpMethod.Post, postUrl))
                        {
                            retryReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                            retryReq.Content = new StringContent(postJson, Encoding.UTF8, "application/json");
                            HttpResponseMessage retryRes = await SharedHttpClient.SendAsync(retryReq);
                            resBody = await retryRes.Content.ReadAsStringAsync();

                            if (retryRes.IsSuccessStatusCode)
                            {
                                screenshotId = ExtractFirstStringRegex(resBody, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                            }
                            else
                            {
                                string retryErr = ExtractAppStoreError(resBody);
                                AppendLog($"[HTTP {(int)retryRes.StatusCode}] Failed to reserve new review screenshot after delete for '{entry.productId}': {retryErr}");
                                return false;
                            }
                        }
                    }
                    else
                    {
                        AppendLog($"[Warning] Could not resolve existing review screenshot ID to replace for '{entry.productId}'.");
                        return false;
                    }
                }
                else
                {
                    string err = ExtractAppStoreError(resBody);
                    AppendLog($"[HTTP {(int)res.StatusCode}] Failed to reserve review screenshot for '{entry.productId}': {err}");
                    return false;
                }
            }

            if (string.IsNullOrEmpty(screenshotId))
            {
                AppendLog($"[Error] Could not retrieve screenshot reservation ID for '{entry.productId}'.");
                return false;
            }

            // Step 2: Parse uploadOperations and upload chunks via PUT
            List<string> opObjects = ExtractJsonObjectsInArray(resBody, "uploadOperations");
            if (opObjects.Count == 0)
            {
                AppendLog($"[Warning] No uploadOperations found in screenshot reservation response for '{entry.productId}'.");
                return false;
            }

            AppendLog($"Uploading {opObjects.Count} screenshot chunk(s) ({fileBytes.Length} bytes) for '{entry.productId}'...");

            foreach (string opJson in opObjects)
            {
                string method = ExtractFirstStringRegex(opJson, "\"method\"\\s*:\\s*\"([^\"]+)\"");
                string uploadUrl = ExtractFirstStringRegex(opJson, "\"url\"\\s*:\\s*\"([^\"]+)\"");
                string lengthStr = ExtractFirstStringRegex(opJson, "\"length\"\\s*:\\s*([0-9]+)");
                string offsetStr = ExtractFirstStringRegex(opJson, "\"offset\"\\s*:\\s*([0-9]+)");

                if (string.IsNullOrEmpty(method)) method = "PUT";
                if (string.IsNullOrEmpty(uploadUrl))
                {
                    AppendLog($"[Error] Missing upload URL in operation for '{entry.productId}'.");
                    return false;
                }

                int length = int.TryParse(lengthStr, out int l) ? l : fileBytes.Length;
                int offset = int.TryParse(offsetStr, out int o) ? o : 0;

                byte[] chunk = new byte[length];
                Buffer.BlockCopy(fileBytes, offset, chunk, 0, length);

                using (HttpRequestMessage uploadReq = new HttpRequestMessage(new HttpMethod(method), uploadUrl))
                {
                    uploadReq.Content = new ByteArrayContent(chunk);

                    MatchCollection headerMatches = Regex.Matches(opJson, "{\\s*\"name\"\\s*:\\s*\"([^\"]+)\"\\s*,\\s*\"value\"\\s*:\\s*\"([^\"]+)\"\\s*}");
                    foreach (Match hm in headerMatches)
                    {
                        string hName = hm.Groups[1].Value;
                        string hVal = hm.Groups[2].Value;
                        if (!uploadReq.Headers.TryAddWithoutValidation(hName, hVal))
                        {
                            uploadReq.Content.Headers.TryAddWithoutValidation(hName, hVal);
                        }
                    }

                    HttpResponseMessage uploadRes = await SharedHttpClient.SendAsync(uploadReq);
                    if (!uploadRes.IsSuccessStatusCode)
                    {
                        string uploadErr = await uploadRes.Content.ReadAsStringAsync();
                        AppendLog($"[HTTP {(int)uploadRes.StatusCode}] Screenshot chunk upload failed for '{entry.productId}': {uploadErr}");
                        return false;
                    }
                }
            }

            // Step 3: Commit screenshot via PATCH /v1/inAppPurchaseAppStoreReviewScreenshots/{id}
            string patchUrl = $"{AppleApiV1BaseUrl}/inAppPurchaseAppStoreReviewScreenshots/{screenshotId}";
            string patchJson = $"{{\"data\":{{\"type\":\"inAppPurchaseAppStoreReviewScreenshots\",\"id\":\"{screenshotId}\",\"attributes\":{{\"uploaded\":true}}}}}}";

            AppendLog($"Committing Review Screenshot: PATCH {patchUrl}");

            using (HttpRequestMessage commitReq = new HttpRequestMessage(new HttpMethod("PATCH"), patchUrl))
            {
                commitReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                commitReq.Content = new StringContent(patchJson, Encoding.UTF8, "application/json");
                HttpResponseMessage commitRes = await SharedHttpClient.SendAsync(commitReq);
                string commitBody = await commitRes.Content.ReadAsStringAsync();

                if (!commitRes.IsSuccessStatusCode)
                {
                    string commitErr = ExtractAppStoreError(commitBody);
                    AppendLog($"[HTTP {(int)commitRes.StatusCode}] Failed to commit screenshot for '{entry.productId}': {commitErr}");
                    return false;
                }

                AppendLog($"[Success] Review screenshot uploaded and committed for '{entry.productId}' (Screenshot ID: {screenshotId}).");
            }

            return true;
        }

        private async Task<string> LookupRemoteIapIdAsync(string productId, string token)
        {
            try
            {
                string lookupUrl = $"{AppleApiV1BaseUrl}/apps/{_appleAppId}/inAppPurchasesV2?filter[productId]={Uri.EscapeDataString(productId)}";
                using (HttpRequestMessage lookupReq = new HttpRequestMessage(HttpMethod.Get, lookupUrl))
                {
                    lookupReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    HttpResponseMessage lookupRes = await SharedHttpClient.SendAsync(lookupReq);
                    string lookupBody = await lookupRes.Content.ReadAsStringAsync();
                    return ExtractFirstStringRegex(lookupBody, "\"id\"\\s*:\\s*\"([^\"]+)\"");
                }
            }
            catch
            {
                return "";
            }
        }

        public async Task SetAvailabilityForSelectedAsync()
        {
            if (string.IsNullOrEmpty(_appleAppId))
            {
                await TestAuthenticationAndFetchAppIdAsync();
                if (string.IsNullOrEmpty(_appleAppId))
                {
                    EditorUtility.DisplayDialog("Error", "Missing Apple App ID. Please fetch or enter it first.", "OK");
                    return;
                }
            }

            string token = await ObtainAccessTokenAsync();
            if (string.IsNullOrEmpty(token))
            {
                EditorUtility.DisplayDialog("Error", "Authentication failed. Check your API credentials.", "OK");
                return;
            }

            _isBusy = true;
            try
            {
                int successCount = 0;
                int failedCount = 0;
                for (int i = 0; i < _entries.Count; i++)
                {
                    AppleIAPReviewEntry entry = _entries[i];
                    if (!entry.selected) continue;

                    if (string.IsNullOrEmpty(entry.remoteIapId))
                    {
                        entry.remoteIapId = await LookupRemoteIapIdAsync(entry.productId, token);
                    }

                    if (string.IsNullOrEmpty(entry.remoteIapId))
                    {
                        AppendLog($"[Warning] Skipping '{entry.productId}': No remote IAP ID found.");
                        failedCount++;
                        continue;
                    }

                    entry.syncStatus = RemoteSyncStatus.Checking;
                    entry.statusMessage = "Setting availability...";
                    Repaint();

                    bool success = await SetAvailabilityAsync(entry, token);
                    if (success)
                    {
                        entry.syncStatus = RemoteSyncStatus.PublishedSuccess;
                        entry.statusMessage = "Availability OK";
                        successCount++;
                    }
                    else
                    {
                        failedCount++;
                    }
                    Repaint();
                    await Task.Delay(200);
                }

                AppendLog($"[Availability Finished] Completed: {successCount} succeeded, {failedCount} failed.");
            }
            finally
            {
                _isBusy = false;
                Repaint();
            }
        }

        public async Task UploadScreenshotsForSelectedAsync()
        {
            if (string.IsNullOrEmpty(_reviewScreenshotPath) || !File.Exists(_reviewScreenshotPath))
            {
                EditorUtility.DisplayDialog("No Screenshot File", "Please select a valid Review Screenshot image (PNG/JPG, at least 640x920) in the configuration section above first.", "OK");
                return;
            }

            string token = await ObtainAccessTokenAsync();
            if (string.IsNullOrEmpty(token))
            {
                EditorUtility.DisplayDialog("Error", "Authentication failed. Check your API credentials.", "OK");
                return;
            }

            _isBusy = true;
            try
            {
                int successCount = 0;
                int failedCount = 0;
                for (int i = 0; i < _entries.Count; i++)
                {
                    AppleIAPReviewEntry entry = _entries[i];
                    if (!entry.selected) continue;

                    if (string.IsNullOrEmpty(entry.remoteIapId))
                    {
                        entry.remoteIapId = await LookupRemoteIapIdAsync(entry.productId, token);
                    }

                    if (string.IsNullOrEmpty(entry.remoteIapId))
                    {
                        AppendLog($"[Warning] Skipping '{entry.productId}': No remote IAP ID found.");
                        failedCount++;
                        continue;
                    }

                    entry.syncStatus = RemoteSyncStatus.Checking;
                    entry.statusMessage = "Uploading screenshot...";
                    Repaint();

                    bool success = await UploadReviewScreenshotAsync(entry, token);
                    if (success)
                    {
                        entry.syncStatus = RemoteSyncStatus.PublishedSuccess;
                        entry.statusMessage = "Screenshot OK";
                        successCount++;
                    }
                    else
                    {
                        failedCount++;
                    }
                    Repaint();
                    await Task.Delay(200);
                }

                AppendLog($"[Screenshot Upload Finished] Completed: {successCount} succeeded, {failedCount} failed.");
            }
            finally
            {
                _isBusy = false;
                Repaint();
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        // Helpers: Cryptography, Parsing & String Formatting
        // ─────────────────────────────────────────────────────────────────────

        private static byte[] ExtractPrivateKeyBytes(string pemContent)
        {
            string cleaned = Regex.Replace(pemContent, @"-----BEGIN [^-]+-----", "")
                .Replace("-----END PRIVATE KEY-----", "")
                .Replace("-----END EC PRIVATE KEY-----", "")
                .Replace("\r", "")
                .Replace("\n", "")
                .Trim();

            return Convert.FromBase64String(cleaned);
        }

        /// <summary>
        /// Converts an ECDSA signature to IEEE P1363 (64 bytes: 32 bytes R || 32 bytes S) as expected by JWT ES256.
        /// If the runtime returns ASN.1 DER (e.g. 70-72 bytes), decodes R and S integers and pads to 32 bytes each.
        /// </summary>
        private static byte[] ConvertDerToIeeeP1363(byte[] signature)
        {
            if (signature.Length == 64)
            {
                return signature;
            }

            int index = 0;
            if (index >= signature.Length || signature[index++] != 0x30)
            {
                return signature;
            }

            int seqLen = signature[index++];
            if ((seqLen & 0x80) != 0)
            {
                int bytesCount = seqLen & 0x7F;
                index += bytesCount;
            }

            if (index >= signature.Length || signature[index++] != 0x02) return signature;
            int rLen = signature[index++];
            byte[] r = new byte[rLen];
            Buffer.BlockCopy(signature, index, r, 0, rLen);
            index += rLen;

            if (index >= signature.Length || signature[index++] != 0x02) return signature;
            int sLen = signature[index++];
            byte[] s = new byte[sLen];
            Buffer.BlockCopy(signature, index, s, 0, sLen);

            byte[] result = new byte[64];
            CopyIntegerToBigEndian32(r, result, 0);
            CopyIntegerToBigEndian32(s, result, 32);
            return result;
        }

        private static void CopyIntegerToBigEndian32(byte[] source, byte[] target, int targetOffset)
        {
            int srcOffset = 0;
            int srcLen = source.Length;
            while (srcLen > 32 && source[srcOffset] == 0)
            {
                srcOffset++;
                srcLen--;
            }

            if (srcLen > 32)
            {
                srcOffset += (srcLen - 32);
                srcLen = 32;
            }

            int destStart = targetOffset + (32 - srcLen);
            Buffer.BlockCopy(source, srcOffset, target, destStart, srcLen);
        }

        private static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        private static List<string> ExtractJsonObjectsInArray(string json, string arrayKey)
        {
            List<string> list = new List<string>();
            int keyIdx = json.IndexOf($"\"{arrayKey}\"", StringComparison.Ordinal);
            if (keyIdx < 0) return list;

            int openBracket = json.IndexOf('[', keyIdx);
            if (openBracket < 0) return list;

            int depth = 0;
            int objStart = -1;
            for (int i = openBracket; i < json.Length; i++)
            {
                char c = json[i];
                if (c == '{')
                {
                    if (objStart < 0)
                    {
                        objStart = i;
                        depth = 1;
                    }
                    else
                    {
                        depth++;
                    }
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0 && objStart >= 0)
                    {
                        list.Add(json.Substring(objStart, i - objStart + 1));
                        objStart = -1;
                    }
                }
                else if (c == ']' && depth == 0)
                {
                    break;
                }
            }
            return list;
        }

        private static string ExtractFirstStringRegex(string json, string pattern)
        {
            Match m = Regex.Match(json, pattern);
            if (m.Success)
            {
                return m.Groups[1].Value;
            }
            return "";
        }

        private static string ExtractAppStoreError(string responseBody)
        {
            Match detailMatch = Regex.Match(responseBody, "\"detail\"\\s*:\\s*\"([^\"]+)\"");
            if (detailMatch.Success)
            {
                return detailMatch.Groups[1].Value;
            }
            Match titleMatch = Regex.Match(responseBody, "\"title\"\\s*:\\s*\"([^\"]+)\"");
            if (titleMatch.Success)
            {
                return titleMatch.Groups[1].Value;
            }
            return responseBody;
        }

        private static string SanitizeText(string input, int maxLength)
        {
            if (string.IsNullOrEmpty(input))
            {
                return "";
            }
            string cleaned = input.Replace("\r", " ").Replace("\n", " ").Trim();
            if (cleaned.Length > maxLength)
            {
                return cleaned.Substring(0, maxLength);
            }
            return cleaned;
        }

        private static string EscapeJson(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "";
            }
            return value
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r")
                .Replace("\t", "\\t");
        }

        private void SetAllSelected(bool selected)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                _entries[i].selected = selected;
            }
        }

        private int CountSelected()
        {
            int count = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].selected) count++;
            }
            return count;
        }

        private void AppendLog(string message)
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            _logs.Add(line);
            _logScrollPos.y = float.MaxValue;
            Debug.Log($"[AppleIAPReviewAndPublish] {message}");
        }
    }
}
#endif
