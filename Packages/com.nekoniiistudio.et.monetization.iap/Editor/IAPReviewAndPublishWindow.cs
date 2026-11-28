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

namespace ET.Monetization.Editor
{
    /// <summary>
    /// Editor window under ETools/Review and Publish IAP.
    /// Allows reviewing IAP items from the project catalog, validating Google Play constraints,
    /// inspecting OneTimeProduct JSON payloads, and publishing/syncing directly to the
    /// Google Play Developer API (androidpublisher v3 - monetization.onetimeproducts).
    /// Reference: https://developers.google.com/android-publisher/api-ref/rest/v3/monetization.onetimeproducts
    /// </summary>
    public class IAPReviewAndPublishWindow : EditorWindow
    {
        private const string GettingStartedUrl = "https://developers.google.com/android-publisher/getting_started";
        private const string OneTimeProductsDocsUrl = "https://developers.google.com/android-publisher/api-ref/rest/v3/monetization.onetimeproducts";
        private const string GoogleCloudConsoleUrl = "https://console.cloud.google.com/apis/library/androidpublisher.googleapis.com";
        private const string PlayConsoleUsersUrl = "https://play.google.com/console/u/0/developers/users-and-permissions";
        private const string OAuthScope = "https://www.googleapis.com/auth/androidpublisher";
        private const string DefaultTokenUri = "https://oauth2.googleapis.com/token";
        private const string AndroidPublisherBaseUrl = "https://androidpublisher.googleapis.com/androidpublisher/v3/applications";

        private const string PrefKeyPackageName = "ETools_IAP_PackageName";
        private const string PrefKeyServiceAccountPath = "ETools_IAP_ServiceAccountPath";
        private const string PrefKeyAuthMode = "ETools_IAP_AuthMode";
        private const string PrefKeyDefaultLanguage = "ETools_IAP_DefaultLanguage";
        private const string PrefKeyDefaultRegion = "ETools_IAP_DefaultRegion";
        private const string PrefKeyDefaultCurrency = "ETools_IAP_DefaultCurrency";
        private const string PrefKeyRegionsVersion = "ETools_IAP_RegionsVersion";
        private const string PrefKeyPurchaseOptionId = "ETools_IAP_PurchaseOptionId";
        private const string PrefKeyAutoConvertAllRegions = "ETools_IAP_AutoConvertAllRegions";
        private const string PrefKeyUsePredefinedRegionalPrices = "ETools_IAP_UsePredefinedRegionalPrices";

        private const int MaxGoogleTitleLength = 55;
        private const int MaxGoogleDescLength = 200;

        private const float ColUseWidth = 32f;
        private const float ColIconWidth = 44f;
        private const float ColSkuWidth = 145f;
        private const float ColShelfWidth = 105f;
        private const float ColStatusWidth = 80f;
        private const float ColTitleWidth = 185f;
        private const float ColDescMinWidth = 280f;
        private const float ColTagWidth = 140f;
        private const float ColSyncWidth = 115f;
        private const float ColActionsWidth = 175f;

        public enum AuthMode
        {
            ServiceAccountJson = 0,
            DirectBearerToken = 1
        }

        public enum RemoteSyncStatus
        {
            Unchecked = 0,
            Checking = 1,
            NewOnPlay = 2,
            ExistsOnPlay = 3,
            PublishedSuccess = 4,
            Error = 5
        }

        [Serializable]
        public class IAPReviewEntry
        {
            public bool selected = true;
            public string shelfId = "";
            public string productId = "";
            public string purchaseOptionId = "default";
            public Sprite icon;
            public bool isConsumable = true;
            public bool multiQuantityEnabled = false;
            public bool legacyCompatible = true;
            public string state = "ACTIVE";
            public string languageCode = "en-US";
            public string title = "";
            public string description = "";
            public IAPPriceTag priceTag = IAPPriceTag.tag_0_99;
            public float priceUsd = 0.99f;
            public long priceUnits = 0;
            public int priceNanos = 990000000;
            public RemoteSyncStatus syncStatus = RemoteSyncStatus.Unchecked;
            public string statusMessage = "Not checked";
        }

        [Serializable]
        private class ServiceAccountKeyDto
        {
            public string type = "";
            public string project_id = "";
            public string private_key_id = "";
            public string private_key = "";
            public string client_email = "";
            public string token_uri = "";
        }

        [Serializable]
        private class OAuthTokenResponseDto
        {
            public string access_token = "";
            public string token_type = "";
            public int expires_in = 0;
            public string error = "";
            public string error_description = "";
        }

        private static readonly HttpClient SharedHttpClient = new HttpClient();

        private struct CachedRegionalPricing
        {
            public List<RegionalConfig> regions;
            public string regionalConfigsJson;
            public string newRegionsConfigJson;
            public int regionCount;
        }

        private struct RegionalConfig
        {
            public string regionCode;
            public string currencyCode;
            public string units;
            public long nanos;
        }

        private static readonly HashSet<string> KnownUnbillableRegions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ET", // Ethiopia does not support in-app purchase billing on Google Play
            "MN"  // Mongolia is not billable at regions version 2025/01
        };

        private readonly List<IAPReviewEntry> _entries = new List<IAPReviewEntry>();
        private readonly List<string> _logs = new List<string>();
        private readonly Dictionary<string, CachedRegionalPricing> _regionalConfigsCache =
            new Dictionary<string, CachedRegionalPricing>(StringComparer.OrdinalIgnoreCase);

        private AuthMode _authMode = AuthMode.ServiceAccountJson;
        private string _packageName = "";
        private string _serviceAccountJsonPath = "";
        private string _directAccessToken = "";
        private string _cachedAccessToken = "";
        private DateTime _cachedTokenExpiryUtc = DateTime.MinValue;

        private string _defaultLanguage = "en-US";
        private string _defaultRegion = "US";
        private string _defaultCurrency = "USD";
        private string _regionsVersion = "2025/01";
        private string _defaultPurchaseOptionId = "default";
        private bool _allowMissingOnPatch = true;
        private bool _activatePurchaseOptionAfterPatch = true;
        private bool _autoConvertAllRegions = true;
        private bool _usePredefinedRegionalPrices = true;

        private bool _showGettingStartedHelp = false;
        private bool _showPayloadPreview = false;
        private string _previewJsonText = "";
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

        [MenuItem("ETools/Google Play Store - Review and Publish IAP", priority = 10)]
        public static void ShowWindow()
        {
            IAPReviewAndPublishWindow window = GetWindow<IAPReviewAndPublishWindow>("Review & Publish IAP");
            window.minSize = new Vector2(1040f, 650f);
            window.Show();
        }

        private void OnEnable()
        {
            IAPRegionalPricingDatabase.Reload();
            LoadPreferences();
            ReloadFromCatalog();
        }

        private void OnDisable()
        {
            SavePreferences();
        }

        private void LoadPreferences()
        {
            string defaultPkg = PlayerSettings.GetApplicationIdentifier(BuildTargetGroup.Android);
            if (string.IsNullOrEmpty(defaultPkg))
            {
                defaultPkg = Application.identifier;
            }

            _packageName = EditorPrefs.GetString(PrefKeyPackageName, defaultPkg);
            _serviceAccountJsonPath = EditorPrefs.GetString(PrefKeyServiceAccountPath, "");
            _authMode = (AuthMode)EditorPrefs.GetInt(PrefKeyAuthMode, (int)AuthMode.ServiceAccountJson);
            _defaultLanguage = EditorPrefs.GetString(PrefKeyDefaultLanguage, "en-US");
            _defaultRegion = EditorPrefs.GetString(PrefKeyDefaultRegion, "US");
            _defaultCurrency = EditorPrefs.GetString(PrefKeyDefaultCurrency, "USD");
            _regionsVersion = EditorPrefs.GetString(PrefKeyRegionsVersion, "2025/01");
            _defaultPurchaseOptionId = EditorPrefs.GetString(PrefKeyPurchaseOptionId, "default");
            _autoConvertAllRegions = EditorPrefs.GetBool(PrefKeyAutoConvertAllRegions, true);
            _usePredefinedRegionalPrices = EditorPrefs.GetBool(PrefKeyUsePredefinedRegionalPrices, true);
            if (string.IsNullOrEmpty(_defaultPurchaseOptionId) || _defaultPurchaseOptionId == "standard")
            {
                _defaultPurchaseOptionId = "default";
            }
        }

        private void SavePreferences()
        {
            EditorPrefs.SetString(PrefKeyPackageName, _packageName);
            EditorPrefs.SetString(PrefKeyServiceAccountPath, _serviceAccountJsonPath);
            EditorPrefs.SetInt(PrefKeyAuthMode, (int)_authMode);
            EditorPrefs.SetString(PrefKeyDefaultLanguage, _defaultLanguage);
            EditorPrefs.SetString(PrefKeyDefaultRegion, _defaultRegion);
            EditorPrefs.SetString(PrefKeyDefaultCurrency, _defaultCurrency);
            EditorPrefs.SetString(PrefKeyRegionsVersion, _regionsVersion);
            EditorPrefs.SetString(PrefKeyPurchaseOptionId, _defaultPurchaseOptionId);
            EditorPrefs.SetBool(PrefKeyAutoConvertAllRegions, _autoConvertAllRegions);
            EditorPrefs.SetBool(PrefKeyUsePredefinedRegionalPrices, _usePredefinedRegionalPrices);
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

            GUILayout.Label("Google Play IAP Review & Publisher (monetization.onetimeproducts v3)", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();

            string helpLabel = _showGettingStartedHelp ? "Hide Setup Guide" : "? Getting Started Guide";
            if (GUILayout.Button(helpLabel, GUILayout.Width(160f)))
            {
                _showGettingStartedHelp = !_showGettingStartedHelp;
            }

            if (GUILayout.Button("Google Play API Docs", GUILayout.Width(150f)))
            {
                Application.OpenURL(GettingStartedUrl);
            }

            if (GUILayout.Button("onetimeproducts Ref", GUILayout.Width(150f)))
            {
                Application.OpenURL(OneTimeProductsDocsUrl);
            }

            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
        }

        private void DrawGettingStartedGuide()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Google Play Developer API (monetization.onetimeproducts) - Setup Checklist", EditorStyles.boldLabel);

            EditorGUILayout.HelpBox(
                "1. Google Cloud Project: Enable 'Google Play Android Developer API' (androidpublisher.googleapis.com).\n" +
                "2. Service Account: Create a Service Account in Google Cloud Console and download its JSON private key.\n" +
                "3. Play Console Permissions: Invite the Service Account in Play Console -> Users and permissions with 'Manage product catalog' and 'View financial data' permissions.\n" +
                "4. OneTimeProduct Resource: Uses 'listings[]' (OneTimeProductListing: languageCode, title, description) and 'purchaseOptions[]' (OneTimeProductPurchaseOption: purchaseOptionId, buyOption, regionalPricingAndAvailabilityConfigs).\n" +
                "5. Upsert via PATCH: Calls PATCH /v3/applications/{packageName}/onetimeproducts/{productId}?allowMissing=true&regionsVersion.version=2025/01&updateMask=listings,purchaseOptions.",
                MessageType.Info);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Open Google Cloud API Library"))
            {
                Application.OpenURL(GoogleCloudConsoleUrl);
            }
            if (GUILayout.Button("Open Play Console Users & Permissions"))
            {
                Application.OpenURL(PlayConsoleUsersUrl);
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
        }

        private void DrawApiConfigurationSection()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("1. Google Play API & OneTimeProduct Configuration", EditorStyles.boldLabel);

            // Package Name Row
            EditorGUILayout.BeginHorizontal();
            _packageName = EditorGUILayout.TextField("Android Package Name", _packageName);
            if (GUILayout.Button("Use PlayerSettings", GUILayout.Width(140f)))
            {
                _packageName = PlayerSettings.GetApplicationIdentifier(BuildTargetGroup.Android);
                SavePreferences();
            }
            EditorGUILayout.EndHorizontal();

            // Auth Mode Row
            _authMode = (AuthMode)EditorGUILayout.EnumPopup("Authentication Method", _authMode);

            if (_authMode == AuthMode.ServiceAccountJson)
            {
                EditorGUILayout.BeginHorizontal();
                _serviceAccountJsonPath = EditorGUILayout.TextField("Service Account JSON Key", _serviceAccountJsonPath);
                if (GUILayout.Button("Browse...", GUILayout.Width(85f)))
                {
                    string selected = EditorUtility.OpenFilePanel("Select Service Account JSON Key", "", "json");
                    if (!string.IsNullOrEmpty(selected))
                    {
                        _serviceAccountJsonPath = selected;
                        _cachedAccessToken = "";
                        SavePreferences();
                    }
                }
                EditorGUILayout.EndHorizontal();
            }
            else
            {
                _directAccessToken = EditorGUILayout.PasswordField("OAuth 2.0 Bearer Token", _directAccessToken);
            }

            // Locale, Region, Currency, RegionsVersion Row
            EditorGUILayout.BeginHorizontal();
            _defaultLanguage = EditorGUILayout.TextField("Language (BCP-47)", _defaultLanguage, GUILayout.Width(240f));
            GUILayout.Space(8f);
            _defaultRegion = EditorGUILayout.TextField("Region Code (ISO)", _defaultRegion, GUILayout.Width(220f));
            GUILayout.Space(8f);
            _defaultCurrency = EditorGUILayout.TextField("Currency (ISO 4217)", _defaultCurrency, GUILayout.Width(230f));
            GUILayout.Space(8f);
            _regionsVersion = EditorGUILayout.TextField("regionsVersion.version", _regionsVersion, GUILayout.Width(250f));
            EditorGUILayout.EndHorizontal();

            // Worldwide Availability Row
            EditorGUILayout.BeginHorizontal();
            _usePredefinedRegionalPrices = EditorGUILayout.ToggleLeft(
                "Use Predefined 172-Region Tax Reference CSV Prices (e.g. Vietnam VND 22,000 for tag_1.99)",
                _usePredefinedRegionalPrices,
                GUILayout.Width(620f));
            if (!_usePredefinedRegionalPrices)
            {
                _autoConvertAllRegions = EditorGUILayout.ToggleLeft(
                    "Live Google Play convertRegionPrices fallback",
                    _autoConvertAllRegions);
            }
            EditorGUILayout.EndHorizontal();

            // Purchase Option & Patch Options Row
            EditorGUILayout.BeginHorizontal();
            _defaultPurchaseOptionId = EditorGUILayout.TextField("Default purchaseOptionId", _defaultPurchaseOptionId, GUILayout.Width(280f));
            GUILayout.Space(12f);
            _allowMissingOnPatch = EditorGUILayout.ToggleLeft("allowMissing=true (Create if New)", _allowMissingOnPatch, GUILayout.Width(220f));
            _activatePurchaseOptionAfterPatch = EditorGUILayout.ToggleLeft("Sync State (batchUpdateStates)", _activatePurchaseOptionAfterPatch, GUILayout.Width(220f));
            EditorGUILayout.EndHorizontal();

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

            if (GUILayout.Button("Review Regional Prices (CSV)", GUILayout.Height(26f), GUILayout.Width(190f)))
            {
                IAPRegionalPriceReviewWindow.ShowWindow();
            }

            GUILayout.FlexibleSpace();

            if (GUILayout.Button("Test Auth Token", GUILayout.Height(26f), GUILayout.Width(115f)))
            {
                _ = TestAuthenticationAsync();
            }

            if (GUILayout.Button("Test Worldwide Pricing", GUILayout.Height(26f), GUILayout.Width(155f)))
            {
                _ = TestConvertRegionPricesAsync();
            }

            if (GUILayout.Button("Check Remote (All)", GUILayout.Height(26f), GUILayout.Width(135f)))
            {
                _ = FetchRemoteProductsAsync();
            }

            if (GUILayout.Button("Initialize & Test IAP", GUILayout.Height(26f), GUILayout.Width(145f)))
            {
                IAPDiagnosticWindow.ShowWindow();
            }

            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.35f, 0.85f, 0.45f);
            if (GUILayout.Button("Publish Selected to Google Play", GUILayout.Height(26f), GUILayout.Width(210f)))
            {
                if (EditorUtility.DisplayDialog(
                    "Publish OneTimeProducts to Google Play",
                    $"Are you sure you want to publish {CountSelected()} selected OneTimeProduct(s) to package '{_packageName}'?\n\n" +
                    "Endpoint: monetization.onetimeproducts.patch",
                    "Publish Now",
                    "Cancel"))
                {
                    _ = PublishSelectedProductsAsync();
                }
            }
            GUI.backgroundColor = prevBg;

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
                $"Catalog Summary: {_entries.Count} OneTimeProduct(s) | {selectedCount} selected | {validCount}/{_entries.Count} pass local validation",
                EditorStyles.miniLabel);

            EditorGUILayout.EndVertical();
        }

        private void DrawProductReviewTable()
        {
            EnsureStyles();

            EditorGUILayout.BeginVertical(EditorStyles.helpBox, GUILayout.ExpandHeight(true));
            EditorGUILayout.LabelField("2. Review & Edit OneTimeProducts (IAP Store Info & Listings)", EditorStyles.boldLabel);

            _tableScrollPos = EditorGUILayout.BeginScrollView(_tableScrollPos);

            // Table Header inside ScrollView so it scrolls horizontally with content rows
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("Use", EditorStyles.miniBoldLabel, GUILayout.Width(ColUseWidth));
            GUILayout.Label("Icon", EditorStyles.miniBoldLabel, GUILayout.Width(ColIconWidth));
            GUILayout.Label("productId", EditorStyles.miniBoldLabel, GUILayout.Width(ColSkuWidth));
            GUILayout.Label("Shelf / Type", EditorStyles.miniBoldLabel, GUILayout.Width(ColShelfWidth));
            GUILayout.Label("Option State", EditorStyles.miniBoldLabel, GUILayout.Width(ColStatusWidth));
            GUILayout.Label($"Listing Title (max {MaxGoogleTitleLength})", EditorStyles.miniBoldLabel, GUILayout.Width(ColTitleWidth));
            GUILayout.Label($"Listing Description (max {MaxGoogleDescLength})", EditorStyles.miniBoldLabel, GUILayout.MinWidth(ColDescMinWidth), GUILayout.ExpandWidth(true));
            GUILayout.Label("Price Tag (172 Reg)", EditorStyles.miniBoldLabel, GUILayout.Width(ColTagWidth));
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

        private void DrawProductRow(IAPReviewEntry entry)
        {
            string validationError = ValidateEntry(entry);
            bool isValid = string.IsNullOrEmpty(validationError);

            float titleHeight = Mathf.Max(42f, _wrappedTextAreaStyle.CalcHeight(new GUIContent(entry.title), ColTitleWidth) + 6f);
            float descHeight = Mathf.Max(42f, _wrappedTextAreaStyle.CalcHeight(new GUIContent(entry.description), ColDescMinWidth) + 6f);
            float rowTextHeight = Mathf.Max(titleHeight, descHeight);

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

            string typeLabel = entry.isConsumable ? "Consumable" : "NonConsumable";
            GUILayout.Label($"{entry.shelfId}\n({typeLabel})", EditorStyles.miniLabel, GUILayout.Width(ColShelfWidth));

            int stateIdx = entry.state == "ACTIVE" ? 0 : (entry.state == "INACTIVE" ? 1 : 2);
            int newStateIdx = EditorGUILayout.Popup(stateIdx, new[] { "ACTIVE", "INACTIVE", "DRAFT" }, GUILayout.Width(ColStatusWidth));
            entry.state = newStateIdx == 0 ? "ACTIVE" : (newStateIdx == 1 ? "INACTIVE" : "DRAFT");

            entry.title = EditorGUILayout.TextArea(
                entry.title,
                _wrappedTextAreaStyle,
                GUILayout.Width(ColTitleWidth),
                GUILayout.Height(rowTextHeight));

            entry.description = EditorGUILayout.TextArea(
                entry.description,
                _wrappedTextAreaStyle,
                GUILayout.MinWidth(ColDescMinWidth),
                GUILayout.ExpandWidth(true),
                GUILayout.Height(rowTextHeight));

            EditorGUI.BeginChangeCheck();
            int curTag = (int)entry.priceTag;
            int newTag = EditorGUILayout.Popup(curTag, IAPPriceTagExtensions.DisplayLabels, GUILayout.Width(ColTagWidth));
            if (EditorGUI.EndChangeCheck() || newTag != curTag)
            {
                entry.priceTag = (IAPPriceTag)newTag;
                entry.priceUsd = entry.priceTag.ToUsd();
                UpdateUnitsAndNanos(entry);
            }

            DrawSyncStatusBadge(entry, GUILayout.Width(ColSyncWidth));

            GUI.enabled = !_isBusy;
            if (GUILayout.Button(new GUIContent("Prices", "Review 172 regional prices for this tag (e.g. Vietnam VND 22,000)"), EditorStyles.miniButtonLeft, GUILayout.Width(46f)))
            {
                IAPRegionalPriceReviewWindow.Open(entry.productId, entry.priceTag);
            }
            if (GUILayout.Button("JSON", EditorStyles.miniButtonMid, GUILayout.Width(38f)))
            {
                _previewProductId = entry.productId;
                _previewJsonText = BuildOneTimeProductJson(entry);
                _showPayloadPreview = true;
            }
            if (GUILayout.Button("Check", EditorStyles.miniButtonMid, GUILayout.Width(42f)))
            {
                _ = CheckSingleProductOnPlayAsync(entry);
            }
            if (GUILayout.Button("Pub", EditorStyles.miniButtonRight, GUILayout.Width(38f)))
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

        private void DrawSyncStatusBadge(IAPReviewEntry entry, GUILayoutOption widthOption)
        {
            Color prevColor = GUI.contentColor;
            string label = entry.statusMessage;

            switch (entry.syncStatus)
            {
                case RemoteSyncStatus.Checking:
                    GUI.contentColor = Color.yellow;
                    label = "Checking...";
                    break;
                case RemoteSyncStatus.NewOnPlay:
                    GUI.contentColor = new Color(0.4f, 0.8f, 1f);
                    label = "New (Will Create)";
                    break;
                case RemoteSyncStatus.ExistsOnPlay:
                    GUI.contentColor = new Color(0.5f, 1f, 0.6f);
                    label = "Exists on Play";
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
            EditorGUILayout.BeginVertical(EditorStyles.helpBox, GUILayout.Height(165f));
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField($"OneTimeProduct REST Payload Preview — productId: {_previewProductId}", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Copy JSON", EditorStyles.miniButton, GUILayout.Width(80f)))
            {
                EditorGUIUtility.systemCopyBuffer = _previewJsonText;
                AppendLog($"Copied OneTimeProduct JSON payload for '{_previewProductId}' to clipboard.");
            }
            if (GUILayout.Button("Close", EditorStyles.miniButton, GUILayout.Width(55f)))
            {
                _showPayloadPreview = false;
            }
            EditorGUILayout.EndHorizontal();

            _previewScrollPos = EditorGUILayout.BeginScrollView(_previewScrollPos);
            EditorGUILayout.TextArea(_previewJsonText, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
            EditorGUILayout.EndVertical();
        }

        private void DrawActivityLogSection()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox, GUILayout.Height(130f));
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("3. Google Play API Activity Log", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Copy Log", EditorStyles.miniButton, GUILayout.Width(75f)))
            {
                EditorGUIUtility.systemCopyBuffer = string.Join("\n", _logs);
                Debug.Log("[IAPReviewAndPublish] Copied activity log to clipboard.");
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
            _regionalConfigsCache.Clear();

            var items = IAPCatalogAdapter.LoadCatalogItems(out string sourceDesc);
            if (items == null || items.Count == 0)
            {
                AppendLog($"[Warning] No IAP items found via catalog adapter ({sourceDesc}).");
                return;
            }

            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                string title = SanitizeText(!string.IsNullOrEmpty(it.defaultTitle) ? it.defaultTitle : it.productId, MaxGoogleTitleLength);
                string description = SanitizeText(!string.IsNullOrEmpty(it.defaultDescription) ? it.defaultDescription : $"In-game purchase item for {it.productId}", MaxGoogleDescLength);

                IAPReviewEntry entry = new IAPReviewEntry
                {
                    selected = true,
                    shelfId = it.shelfId,
                    productId = it.productId,
                    purchaseOptionId = string.IsNullOrEmpty(_defaultPurchaseOptionId) ? "default" : _defaultPurchaseOptionId,
                    icon = it.icon,
                    isConsumable = it.isConsumable,
                    multiQuantityEnabled = it.isConsumable,
                    legacyCompatible = true,
                    state = "ACTIVE",
                    languageCode = _defaultLanguage,
                    title = title,
                    description = description,
                    priceTag = it.priceTag,
                    priceUsd = it.priceUsd,
                    syncStatus = RemoteSyncStatus.Unchecked,
                    statusMessage = "Unchecked"
                };

                UpdateUnitsAndNanos(entry);
                _entries.Add(entry);
            }

            AppendLog($"Loaded {_entries.Count} unique OneTimeProduct(s) from {sourceDesc}.");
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
                    defaultTitle = entry.title,
                    defaultDescription = entry.description
                });
            }

            bool success = IAPCatalogAdapter.SaveCatalogItems(items, out string msg);
            AppendLog(success ? $"[Success] {msg}" : $"[Warning] {msg}");
        }

        private static void UpdateUnitsAndNanos(IAPReviewEntry entry)
        {
            decimal decPrice = Math.Round((decimal)entry.priceUsd, 2, MidpointRounding.AwayFromZero);
            long wholeUnits = (long)decimal.Truncate(decPrice);
            decimal fraction = decPrice - wholeUnits;
            int nanos = (int)Math.Round(fraction * 1_000_000_000m, 0, MidpointRounding.AwayFromZero);

            entry.priceUnits = wholeUnits;
            entry.priceNanos = nanos;
        }

        public static string ValidateEntry(IAPReviewEntry entry)
        {
            if (string.IsNullOrEmpty(entry.productId))
            {
                return "productId cannot be empty.";
            }

            // Google Play productId rule: must start with lowercase letter or number, and contain only [a-z0-9_.]
            if (!Regex.IsMatch(entry.productId, @"^[a-z0-9][a-z0-9_.]*$"))
            {
                return "Google Play productId must start with a lowercase letter or digit and contain only lowercase letters (a-z), digits (0-9), underscores (_), or periods (.).";
            }

            if (string.IsNullOrEmpty(entry.title))
            {
                return "Listing title cannot be empty.";
            }

            if (entry.title.Length > MaxGoogleTitleLength)
            {
                return $"Listing title exceeds Google Play limit of {MaxGoogleTitleLength} characters (current: {entry.title.Length}).";
            }

            if (string.IsNullOrEmpty(entry.description))
            {
                return "Listing description cannot be empty.";
            }

            if (entry.description.Length > MaxGoogleDescLength)
            {
                return $"Listing description exceeds Google Play limit of {MaxGoogleDescLength} characters (current: {entry.description.Length}).";
            }

            if (entry.priceUnits <= 0 && entry.priceNanos <= 0)
            {
                return "Price must be greater than 0.";
            }

            return "";
        }

        // ─────────────────────────────────────────────────────────────────────
        // Google Play REST Payload Construction (monetization.onetimeproducts)
        // Reference: https://developers.google.com/android-publisher/api-ref/rest/v3/monetization.onetimeproducts#OneTimeProduct
        // ─────────────────────────────────────────────────────────────────────

        public string BuildOneTimeProductJson(
            IAPReviewEntry entry,
            string customRegionalConfigsJson = null,
            string customNewRegionsConfigJson = null)
        {
            UpdateUnitsAndNanos(entry);

            string escapedPkg = EscapeJson(_packageName);
            string escapedProdId = EscapeJson(entry.productId);
            string escapedLang = EscapeJson(string.IsNullOrEmpty(entry.languageCode) ? _defaultLanguage : entry.languageCode);
            string escapedTitle = EscapeJson(entry.title);
            string escapedDesc = EscapeJson(entry.description);
            string escapedOptionId = EscapeJson(string.IsNullOrEmpty(entry.purchaseOptionId) ? _defaultPurchaseOptionId : entry.purchaseOptionId);
            string escapedRegion = EscapeJson(_defaultRegion);
            string escapedCurrency = EscapeJson(_defaultCurrency);
            string unitsStr = entry.priceUnits.ToString(CultureInfo.InvariantCulture);
            string nanosStr = entry.priceNanos.ToString(CultureInfo.InvariantCulture);
            string legacyBool = entry.legacyCompatible ? "true" : "false";
            string multiQtyBool = entry.multiQuantityEnabled ? "true" : "false";

            string regionalConfigsJson = customRegionalConfigsJson;
            string newRegionsConfigJson = customNewRegionsConfigJson;

            if (string.IsNullOrEmpty(regionalConfigsJson) && _usePredefinedRegionalPrices)
            {
                var predefinedConfigs = IAPRegionalPricingDatabase.GetGooglePlayRegionalConfigs(entry.priceTag, KnownUnbillableRegions);
                regionalConfigsJson = BuildRegionalConfigsJson(predefinedConfigs);
                if (string.IsNullOrEmpty(newRegionsConfigJson))
                {
                    newRegionsConfigJson = BuildNewRegionsConfigJsonForTag(entry.priceTag);
                }
            }
            else if (string.IsNullOrEmpty(regionalConfigsJson) && _autoConvertAllRegions)
            {
                string cacheKey = $"USD_{entry.priceUnits}_{entry.priceNanos}";
                if (_regionalConfigsCache.TryGetValue(cacheKey, out CachedRegionalPricing cached))
                {
                    regionalConfigsJson = cached.regionalConfigsJson;
                    newRegionsConfigJson = cached.newRegionsConfigJson;
                }
            }

            if (string.IsNullOrEmpty(regionalConfigsJson))
            {
                regionalConfigsJson =
$@"        {{
          ""regionCode"": ""{escapedRegion}"",
          ""price"": {{
            ""currencyCode"": ""{escapedCurrency}"",
            ""units"": ""{unitsStr}"",
            ""nanos"": {nanosStr}
          }},
          ""availability"": ""AVAILABLE""
        }}";
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine($"  \"packageName\": \"{escapedPkg}\",");
            sb.AppendLine($"  \"productId\": \"{escapedProdId}\",");
            sb.AppendLine("  \"listings\": [");
            sb.AppendLine("    {");
            sb.AppendLine($"      \"languageCode\": \"{escapedLang}\",");
            sb.AppendLine($"      \"title\": \"{escapedTitle}\",");
            sb.AppendLine($"      \"description\": \"{escapedDesc}\"");
            sb.AppendLine("    }");
            sb.AppendLine("  ],");
            sb.AppendLine("  \"purchaseOptions\": [");
            sb.AppendLine("    {");
            sb.AppendLine($"      \"purchaseOptionId\": \"{escapedOptionId}\",");
            sb.AppendLine("      \"buyOption\": {");
            sb.AppendLine($"        \"legacyCompatible\": {legacyBool},");
            sb.AppendLine($"        \"multiQuantityEnabled\": {multiQtyBool}");
            sb.AppendLine("      },");
            if (!string.IsNullOrEmpty(newRegionsConfigJson))
            {
                sb.AppendLine(newRegionsConfigJson + ",");
            }
            sb.AppendLine("      \"regionalPricingAndAvailabilityConfigs\": [");
            sb.Append(regionalConfigsJson);
            sb.AppendLine();
            sb.AppendLine("      ]");
            sb.AppendLine("    }");
            sb.AppendLine("  ]");
            sb.Append("}");
            return sb.ToString();
        }

        public string BuildBatchUpdateStatesJson(IAPReviewEntry entry)
        {
            string escapedPkg = EscapeJson(_packageName);
            string escapedProdId = EscapeJson(entry.productId);
            string escapedOptionId = EscapeJson(string.IsNullOrEmpty(entry.purchaseOptionId) ? _defaultPurchaseOptionId : entry.purchaseOptionId);
            string requestKey = entry.state == "INACTIVE" ? "deactivatePurchaseOptionRequest" : "activatePurchaseOptionRequest";

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"requests\": [");
            sb.AppendLine("    {");
            sb.AppendLine($"      \"{requestKey}\": {{");
            sb.AppendLine($"        \"packageName\": \"{escapedPkg}\",");
            sb.AppendLine($"        \"productId\": \"{escapedProdId}\",");
            sb.AppendLine($"        \"purchaseOptionId\": \"{escapedOptionId}\"");
            sb.AppendLine("      }");
            sb.AppendLine("    }");
            sb.AppendLine("  ]");
            sb.Append("}");
            return sb.ToString();
        }

        // ─────────────────────────────────────────────────────────────────────
        // Google Play API Operations (OAuth 2.0 + monetization.onetimeproducts)
        // ─────────────────────────────────────────────────────────────────────

        private async Task TestAuthenticationAsync()
        {
            _isBusy = true;
            Repaint();
            try
            {
                string token = await ObtainAccessTokenAsync();
                if (!string.IsNullOrEmpty(token))
                {
                    int previewLen = Math.Min(12, token.Length);
                    AppendLog($"[Auth Success] Obtained valid Bearer token ({token.Substring(0, previewLen)}...).");
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[Auth Error] {ex.Message}");
            }
            finally
            {
                _isBusy = false;
                Repaint();
            }
        }

        private async Task TestConvertRegionPricesAsync()
        {
            if (string.IsNullOrEmpty(_packageName))
            {
                AppendLog("[Error] Android Package Name is required.");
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

                _regionalConfigsCache.Clear();
                AppendLog("[Worldwide Pricing Test] Querying Google Play pricing:convertRegionPrices for $0.99 USD...");
                CachedRegionalPricing result = await GetOrFetchRegionalPricingAsync(0, 990000000, token);
                if (result.regionCount > 0)
                {
                    AppendLog($"[Worldwide Pricing Test] Success! Retrieved localized pricing for {result.regionCount} countries & regions from Google Play Developer API.");
                    AppendLog("[Worldwide Pricing Test] All products published with 'Worldwide Availability' enabled will be available worldwide (including Vietnam, Asia, Europe, etc.).");
                }
                else
                {
                    AppendLog("[Worldwide Pricing Test] Could not retrieve converted regions. Check activity log above for details.");
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[Worldwide Pricing Test Error] {ex.Message}");
            }
            finally
            {
                _isBusy = false;
                Repaint();
            }
        }

        private async Task<CachedRegionalPricing> GetOrFetchRegionalPricingAsync(long units, int nanos, string token)
        {
            string cacheKey = $"USD_{units}_{nanos}";
            if (_regionalConfigsCache.TryGetValue(cacheKey, out CachedRegionalPricing cached))
            {
                return cached;
            }

            string url = $"{AndroidPublisherBaseUrl}/{Uri.EscapeDataString(_packageName)}/pricing:convertRegionPrices";
            string reqPayload = $"{{\"price\":{{\"currencyCode\":\"USD\",\"units\":\"{units.ToString(CultureInfo.InvariantCulture)}\",\"nanos\":{nanos.ToString(CultureInfo.InvariantCulture)}}}}}";

            AppendLog($"POST {url} (${units}.{nanos:D9} USD)");

            using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, url))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Content = new StringContent(reqPayload, Encoding.UTF8, "application/json");

                HttpResponseMessage resp = await SharedHttpClient.SendAsync(req);
                string body = await resp.Content.ReadAsStringAsync();

                if (!resp.IsSuccessStatusCode)
                {
                    AppendLog($"[Pricing Warning] convertRegionPrices returned HTTP {(int)resp.StatusCode}: {body}");
                    return default;
                }

                Match rvMatch = Regex.Match(body, "\"regionsVersion\"\\s*:\\s*\\{\\s*\"version\"\\s*:\\s*\"([^\"]+)\"");
                if (rvMatch.Success && !string.IsNullOrEmpty(rvMatch.Groups[1].Value))
                {
                    _regionsVersion = rvMatch.Groups[1].Value;
                }

                List<RegionalConfig> regions = ParseConvertedRegionPrices(body);
                if (regions.Count == 0)
                {
                    AppendLog($"[Pricing Warning] convertRegionPrices response contained 0 parsed regions: {body}");
                    return default;
                }

                string regionalJson = BuildRegionalConfigsJson(regions);
                string newRegionsJson = ParseNewRegionsConfigJson(body, units.ToString(CultureInfo.InvariantCulture), nanos);

                CachedRegionalPricing result = new CachedRegionalPricing
                {
                    regions = regions,
                    regionalConfigsJson = regionalJson,
                    newRegionsConfigJson = newRegionsJson,
                    regionCount = regions.Count
                };

                _regionalConfigsCache[cacheKey] = result;

                string usInfo = "";
                string vnInfo = "";
                string jpInfo = "";
                for (int r = 0; r < regions.Count; r++)
                {
                    if (regions[r].regionCode == "US") usInfo = $"{regions[r].units} {regions[r].currencyCode}";
                    else if (regions[r].regionCode == "VN") vnInfo = $"{regions[r].units} {regions[r].currencyCode}";
                    else if (regions[r].regionCode == "JP") jpInfo = $"{regions[r].units} {regions[r].currencyCode}";
                }

                AppendLog($"[Pricing Converted] Cached {regions.Count} regions for ${units}.{nanos:D9} USD (US: {usInfo}, VN: {vnInfo}, JP: {jpInfo}).");
                return result;
            }
        }

        private static List<RegionalConfig> ParseConvertedRegionPrices(string json)
        {
            List<RegionalConfig> list = new List<RegionalConfig>();
            int startIdx = json.IndexOf("\"convertedRegionPrices\"", StringComparison.Ordinal);
            if (startIdx < 0)
            {
                return list;
            }

            int braceOpen = json.IndexOf('{', startIdx);
            if (braceOpen < 0)
            {
                return list;
            }

            int depth = 0;
            int braceClose = -1;
            for (int k = braceOpen; k < json.Length; k++)
            {
                if (json[k] == '{') depth++;
                else if (json[k] == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        braceClose = k;
                        break;
                    }
                }
            }
            if (braceClose < 0)
            {
                return list;
            }

            string mapContent = json.Substring(braceOpen + 1, braceClose - braceOpen - 1);
            int i = 0;
            while (i < mapContent.Length)
            {
                while (i < mapContent.Length && (char.IsWhiteSpace(mapContent[i]) || mapContent[i] == ','))
                {
                    i++;
                }
                if (i >= mapContent.Length)
                {
                    break;
                }

                if (mapContent[i] != '"')
                {
                    i++;
                    continue;
                }

                int keyStart = i + 1;
                int keyEnd = mapContent.IndexOf('"', keyStart);
                if (keyEnd < 0)
                {
                    break;
                }
                string regionKey = mapContent.Substring(keyStart, keyEnd - keyStart).Trim();
                i = keyEnd + 1;

                int colon = mapContent.IndexOf(':', i);
                if (colon < 0)
                {
                    break;
                }
                i = colon + 1;

                int objStart = mapContent.IndexOf('{', i);
                if (objStart < 0)
                {
                    break;
                }

                int objDepth = 0;
                int objEnd = -1;
                for (int j = objStart; j < mapContent.Length; j++)
                {
                    if (mapContent[j] == '{') objDepth++;
                    else if (mapContent[j] == '}')
                    {
                        objDepth--;
                        if (objDepth == 0)
                        {
                            objEnd = j;
                            break;
                        }
                    }
                }
                if (objEnd < 0)
                {
                    break;
                }

                string regionBlock = mapContent.Substring(objStart, objEnd - objStart + 1);
                i = objEnd + 1;

                Match rcMatch = Regex.Match(regionBlock, "\"regionCode\"\\s*:\\s*\"([^\"]+)\"");
                string regionCode = rcMatch.Success ? rcMatch.Groups[1].Value.Trim() : regionKey;

                if (KnownUnbillableRegions.Contains(regionCode))
                {
                    continue;
                }

                Match priceMatch = Regex.Match(regionBlock, "\"price\"\\s*:\\s*\\{([^}]+)\\}");
                if (priceMatch.Success)
                {
                    string priceBlock = priceMatch.Groups[1].Value;
                    Match currMatch = Regex.Match(priceBlock, "\"currencyCode\"\\s*:\\s*\"([^\"]+)\"");
                    Match unitsMatch = Regex.Match(priceBlock, "\"units\"\\s*:\\s*\"?([0-9]+)\"?");
                    Match nanosMatch = Regex.Match(priceBlock, "\"nanos\"\\s*:\\s*([0-9]+)");

                    string curr = currMatch.Success ? currMatch.Groups[1].Value.Trim() : "";
                    string units = unitsMatch.Success ? unitsMatch.Groups[1].Value.Trim() : "0";
                    long nanos = 0;
                    if (nanosMatch.Success)
                    {
                        long.TryParse(nanosMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out nanos);
                    }

                    // Fix: Bulgaria (BG) is pegged to EUR (1 EUR = 1.95583 BGN). Google convertRegionPrices returns EUR,
                    // but Google Play regional version 2025/01 validator strictly expects BGN.
                    if (string.Equals(regionCode, "BG", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(curr, "EUR", StringComparison.OrdinalIgnoreCase))
                    {
                        curr = "BGN";
                        double eurTotal = double.Parse(units, CultureInfo.InvariantCulture) + (nanos / 1_000_000_000.0);
                        double bgnTotal = eurTotal * 1.95583;
                        long bgnUnits = (long)Math.Floor(bgnTotal);
                        long bgnNanos = (long)Math.Round((bgnTotal - bgnUnits) * 1_000_000_000.0);
                        units = bgnUnits.ToString(CultureInfo.InvariantCulture);
                        nanos = bgnNanos;
                    }

                    if (!string.IsNullOrEmpty(regionCode) && !string.IsNullOrEmpty(curr))
                    {
                        list.Add(new RegionalConfig
                        {
                            regionCode = regionCode,
                            currencyCode = curr,
                            units = units,
                            nanos = nanos
                        });
                    }
                }
            }

            return list;
        }

        private static string BuildRegionalConfigsJson(List<GoogleRegionalPriceConfig> list)
        {
            StringBuilder sb = new StringBuilder();
            for (int k = 0; k < list.Count; k++)
            {
                GoogleRegionalPriceConfig cfg = list[k];
                sb.AppendLine("        {");
                sb.AppendLine($"          \"regionCode\": \"{EscapeJson(cfg.regionCode)}\",");
                sb.AppendLine("          \"price\": {");
                sb.AppendLine($"            \"currencyCode\": \"{EscapeJson(cfg.currencyCode)}\",");
                sb.AppendLine($"            \"units\": \"{EscapeJson(cfg.units)}\",");
                sb.AppendLine($"            \"nanos\": {cfg.nanos}");
                sb.AppendLine("          },");
                sb.AppendLine("          \"availability\": \"AVAILABLE\"");
                if (k < list.Count - 1)
                {
                    sb.AppendLine("        },");
                }
                else
                {
                    sb.Append("        }");
                }
            }
            return sb.ToString();
        }

        private static string BuildNewRegionsConfigJsonForTag(IAPPriceTag tag)
        {
            var (usdUnits, usdNanos) = tag.ToUnitsAndNanos();
            var (eurUnits, eurNanos) = IAPRegionalPricingDatabase.GetEurPrice(tag);

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("      \"newRegionsConfig\": {");
            sb.AppendLine("        \"availability\": \"AVAILABLE\",");
            sb.AppendLine("        \"usdPrice\": {");
            sb.AppendLine("          \"currencyCode\": \"USD\",");
            sb.AppendLine($"          \"units\": \"{usdUnits}\",");
            sb.AppendLine($"          \"nanos\": {usdNanos}");
            sb.AppendLine("        },");
            sb.AppendLine("        \"eurPrice\": {");
            sb.AppendLine("          \"currencyCode\": \"EUR\",");
            sb.AppendLine($"          \"units\": \"{eurUnits}\",");
            sb.AppendLine($"          \"nanos\": {eurNanos}");
            sb.AppendLine("        }");
            sb.Append("      }");
            return sb.ToString();
        }

        private static string BuildRegionalConfigsJson(List<RegionalConfig> list)
        {
            StringBuilder sb = new StringBuilder();
            for (int k = 0; k < list.Count; k++)
            {
                RegionalConfig cfg = list[k];
                sb.AppendLine("        {");
                sb.AppendLine($"          \"regionCode\": \"{EscapeJson(cfg.regionCode)}\",");
                sb.AppendLine("          \"price\": {");
                sb.AppendLine($"            \"currencyCode\": \"{EscapeJson(cfg.currencyCode)}\",");
                sb.AppendLine($"            \"units\": \"{EscapeJson(cfg.units)}\",");
                sb.AppendLine($"            \"nanos\": {cfg.nanos}");
                sb.AppendLine("          },");
                sb.AppendLine("          \"availability\": \"AVAILABLE\"");
                if (k < list.Count - 1)
                {
                    sb.AppendLine("        },");
                }
                else
                {
                    sb.Append("        }");
                }
            }
            return sb.ToString();
        }

        private static string ParseNewRegionsConfigJson(string json, string defaultUsdUnits, long defaultUsdNanos)
        {
            string usdUnits = defaultUsdUnits;
            long usdNanos = defaultUsdNanos;
            string eurUnits = defaultUsdUnits;
            long eurNanos = defaultUsdNanos;

            Match otherMatch = Regex.Match(json, "\"convertedOtherRegionsPrice\"\\s*:\\s*\\{([\\s\\S]*?\\}\\s*\\})");
            if (otherMatch.Success)
            {
                string otherBlock = otherMatch.Groups[1].Value;
                Match usdMatch = Regex.Match(otherBlock, "\"usdPrice\"\\s*:\\s*\\{([^}]+)\\}");
                if (usdMatch.Success)
                {
                    Match uMatch = Regex.Match(usdMatch.Groups[1].Value, "\"units\"\\s*:\\s*\"?([0-9]+)\"?");
                    Match nMatch = Regex.Match(usdMatch.Groups[1].Value, "\"nanos\"\\s*:\\s*([0-9]+)");
                    if (uMatch.Success) usdUnits = uMatch.Groups[1].Value;
                    if (nMatch.Success) long.TryParse(nMatch.Groups[1].Value, out usdNanos);
                }

                Match eurMatch = Regex.Match(otherBlock, "\"eurPrice\"\\s*:\\s*\\{([^}]+)\\}");
                if (eurMatch.Success)
                {
                    Match uMatch = Regex.Match(eurMatch.Groups[1].Value, "\"units\"\\s*:\\s*\"?([0-9]+)\"?");
                    Match nMatch = Regex.Match(eurMatch.Groups[1].Value, "\"nanos\"\\s*:\\s*([0-9]+)");
                    if (uMatch.Success) eurUnits = uMatch.Groups[1].Value;
                    if (nMatch.Success) long.TryParse(nMatch.Groups[1].Value, out eurNanos);
                }
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("      \"newRegionsConfig\": {");
            sb.AppendLine("        \"availability\": \"AVAILABLE\",");
            sb.AppendLine("        \"usdPrice\": {");
            sb.AppendLine("          \"currencyCode\": \"USD\",");
            sb.AppendLine($"          \"units\": \"{usdUnits}\",");
            sb.AppendLine($"          \"nanos\": {usdNanos}");
            sb.AppendLine("        },");
            sb.AppendLine("        \"eurPrice\": {");
            sb.AppendLine("          \"currencyCode\": \"EUR\",");
            sb.AppendLine($"          \"units\": \"{eurUnits}\",");
            sb.AppendLine($"          \"nanos\": {eurNanos}");
            sb.AppendLine("        }");
            sb.Append("      }");
            return sb.ToString();
        }

        private async Task FetchRemoteProductsAsync()
        {
            if (string.IsNullOrEmpty(_packageName))
            {
                AppendLog("[Error] Android Package Name is required.");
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

                string url = $"{AndroidPublisherBaseUrl}/{Uri.EscapeDataString(_packageName)}/oneTimeProducts";
                AppendLog($"GET {url}");

                using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    HttpResponseMessage response = await SharedHttpClient.SendAsync(request);
                    string responseBody = await response.Content.ReadAsStringAsync();

                    if (!response.IsSuccessStatusCode)
                    {
                        AppendLog($"[HTTP {(int)response.StatusCode}] Failed to list remote oneTimeProducts: {responseBody}");
                        return;
                    }

                    int existingCount = 0;
                    for (int i = 0; i < _entries.Count; i++)
                    {
                        IAPReviewEntry entry = _entries[i];
                        bool found = Regex.IsMatch(responseBody, $"\"productId\"\\s*:\\s*\"{Regex.Escape(entry.productId)}\"");
                        if (found)
                        {
                            entry.syncStatus = RemoteSyncStatus.ExistsOnPlay;
                            entry.statusMessage = "Exists on Play";
                            existingCount++;
                        }
                        else
                        {
                            entry.syncStatus = RemoteSyncStatus.NewOnPlay;
                            entry.statusMessage = "New (Will Create)";
                        }
                    }

                    AppendLog($"[Sync Check Complete] {existingCount}/{_entries.Count} local OneTimeProduct(s) already exist on Google Play.");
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

        private async Task CheckSingleProductOnPlayAsync(IAPReviewEntry entry)
        {
            if (string.IsNullOrEmpty(_packageName))
            {
                AppendLog("[Error] Android Package Name is required.");
                return;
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

                string url = $"{AndroidPublisherBaseUrl}/{Uri.EscapeDataString(_packageName)}/oneTimeProducts/{Uri.EscapeDataString(entry.productId)}";
                AppendLog($"GET {url}");

                using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    HttpResponseMessage response = await SharedHttpClient.SendAsync(request);
                    string body = await response.Content.ReadAsStringAsync();

                    if (response.IsSuccessStatusCode)
                    {
                        SyncPurchaseOptionIdFromRemoteJson(entry, body);
                        entry.syncStatus = RemoteSyncStatus.ExistsOnPlay;
                        entry.statusMessage = $"Exists ({entry.purchaseOptionId})";
                        AppendLog($"[Found] OneTimeProduct '{entry.productId}' exists on Google Play (purchaseOptionId='{entry.purchaseOptionId}').");
                    }
                    else if ((int)response.StatusCode == 404)
                    {
                        entry.syncStatus = RemoteSyncStatus.NewOnPlay;
                        entry.statusMessage = "New (Will Create)";
                        AppendLog($"[Not Found] OneTimeProduct '{entry.productId}' does not exist yet on Google Play (will be created on PATCH with allowMissing=true).");
                    }
                    else
                    {
                        entry.syncStatus = RemoteSyncStatus.Error;
                        entry.statusMessage = $"HTTP {(int)response.StatusCode}";
                        AppendLog($"[HTTP {(int)response.StatusCode}] Check failed for '{entry.productId}': {body}");
                    }
                }
            }
            catch (Exception ex)
            {
                entry.syncStatus = RemoteSyncStatus.Error;
                entry.statusMessage = ex.Message;
                AppendLog($"[Error] Check '{entry.productId}': {ex.Message}");
            }
            finally
            {
                _isBusy = false;
                Repaint();
            }
        }

        private static void SyncPurchaseOptionIdFromRemoteJson(IAPReviewEntry entry, string remoteJson)
        {
            if (string.IsNullOrEmpty(remoteJson))
            {
                return;
            }

            Match match = Regex.Match(remoteJson, "\"purchaseOptionId\"\\s*:\\s*\"([^\"]+)\"");
            if (match.Success && !string.IsNullOrEmpty(match.Groups[1].Value))
            {
                entry.purchaseOptionId = match.Groups[1].Value;
            }
        }

        private static List<RegionalConfig> ParseRemoteRegionalConfigs(string json)
        {
            List<RegionalConfig> list = new List<RegionalConfig>();
            if (string.IsNullOrEmpty(json)) return list;

            int startIdx = json.IndexOf("\"regionalPricingAndAvailabilityConfigs\"", StringComparison.Ordinal);
            if (startIdx < 0) return list;

            int arrayOpen = json.IndexOf('[', startIdx);
            if (arrayOpen < 0) return list;

            int depth = 0;
            int objStart = -1;
            for (int k = arrayOpen; k < json.Length; k++)
            {
                char c = json[k];
                if (c == '{')
                {
                    if (depth == 0) objStart = k;
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0 && objStart >= 0)
                    {
                        string block = json.Substring(objStart, k - objStart + 1);
                        Match rcMatch = Regex.Match(block, "\"regionCode\"\\s*:\\s*\"([A-Z0-9]+)\"");
                        Match currMatch = Regex.Match(block, "\"currencyCode\"\\s*:\\s*\"([A-Z0-9]+)\"");
                        Match unitsMatch = Regex.Match(block, "\"units\"\\s*:\\s*\"?([0-9]+)\"?");
                        Match nanosMatch = Regex.Match(block, "\"nanos\"\\s*:\\s*([0-9]+)");

                        if (rcMatch.Success && currMatch.Success)
                        {
                            string rc = rcMatch.Groups[1].Value.Trim().ToUpperInvariant();
                            string curr = currMatch.Groups[1].Value.Trim().ToUpperInvariant();
                            string units = unitsMatch.Success ? unitsMatch.Groups[1].Value.Trim() : "0";
                            long nanos = 0;
                            if (nanosMatch.Success)
                            {
                                long.TryParse(nanosMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out nanos);
                            }

                            list.Add(new RegionalConfig
                            {
                                regionCode = rc,
                                currencyCode = curr,
                                units = units,
                                nanos = nanos
                            });
                        }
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

        private async Task PublishSelectedProductsAsync()
        {
            if (string.IsNullOrEmpty(_packageName))
            {
                AppendLog("[Error] Android Package Name is required.");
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

                int successCount = 0;
                int failCount = 0;

                for (int i = 0; i < _entries.Count; i++)
                {
                    IAPReviewEntry entry = _entries[i];
                    if (!entry.selected)
                    {
                        continue;
                    }

                    bool ok = await PublishEntryInternalAsync(entry, token);
                    if (ok)
                    {
                        successCount++;
                    }
                    else
                    {
                        failCount++;
                    }
                    Repaint();
                }

                AppendLog($"[Batch Publish Finished] Succeeded: {successCount}, Failed: {failCount}.");
            }
            catch (Exception ex)
            {
                AppendLog($"[Batch Publish Error] {ex.Message}");
            }
            finally
            {
                _isBusy = false;
                Repaint();
            }
        }

        private async Task PublishSingleProductAsync(IAPReviewEntry entry)
        {
            if (string.IsNullOrEmpty(_packageName))
            {
                AppendLog("[Error] Android Package Name is required.");
                return;
            }

            _isBusy = true;
            Repaint();
            try
            {
                string token = await ObtainAccessTokenAsync();
                if (!string.IsNullOrEmpty(token))
                {
                    await PublishEntryInternalAsync(entry, token);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[Publish Error] {ex.Message}");
            }
            finally
            {
                _isBusy = false;
                Repaint();
            }
        }

        private async Task<bool> PublishEntryInternalAsync(IAPReviewEntry entry, string bearerToken)
        {
            string validationError = ValidateEntry(entry);
            if (!string.IsNullOrEmpty(validationError))
            {
                entry.syncStatus = RemoteSyncStatus.Error;
                entry.statusMessage = validationError;
                AppendLog($"[Skipped '{entry.productId}'] Validation failed: {validationError}");
                return false;
            }

            entry.syncStatus = RemoteSyncStatus.Checking;

            List<RegionalConfig> remoteRegions = null;
            // Pre-fetch existing remote product (if it already exists on Play Console) so we preserve its existing purchaseOptionId and regions
            string getUrl = $"{AndroidPublisherBaseUrl}/{Uri.EscapeDataString(_packageName)}/onetimeproducts/{Uri.EscapeDataString(entry.productId)}";
            using (HttpRequestMessage getReq = new HttpRequestMessage(HttpMethod.Get, getUrl))
            {
                getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
                HttpResponseMessage getResp = await SharedHttpClient.SendAsync(getReq);
                if (getResp.IsSuccessStatusCode)
                {
                    string remoteBody = await getResp.Content.ReadAsStringAsync();
                    SyncPurchaseOptionIdFromRemoteJson(entry, remoteBody);
                    remoteRegions = ParseRemoteRegionalConfigs(remoteBody);
                }
            }

            string allowMissingParam = _allowMissingOnPatch ? "true" : "false";
            string regionsVerParam = Uri.EscapeDataString(string.IsNullOrEmpty(_regionsVersion) ? "2025/01" : _regionsVersion);
            string updateMaskParam = "listings,purchaseOptions";

            string regionalConfigsJson = null;
            string newRegionsConfigJson = null;
            CachedRegionalPricing pricing = default;

            if (_usePredefinedRegionalPrices)
            {
                UpdateUnitsAndNanos(entry);
                var predefinedConfigs = IAPRegionalPricingDatabase.GetGooglePlayRegionalConfigs(entry.priceTag, KnownUnbillableRegions);
                pricing.regions = new List<RegionalConfig>(predefinedConfigs.Count);
                for (int i = 0; i < predefinedConfigs.Count; i++)
                {
                    pricing.regions.Add(new RegionalConfig
                    {
                        regionCode = predefinedConfigs[i].regionCode,
                        currencyCode = predefinedConfigs[i].currencyCode,
                        units = predefinedConfigs[i].units,
                        nanos = predefinedConfigs[i].nanos
                    });
                }
                pricing.regionalConfigsJson = BuildRegionalConfigsJson(pricing.regions);
                pricing.newRegionsConfigJson = BuildNewRegionsConfigJsonForTag(entry.priceTag);
                pricing.regionCount = pricing.regions.Count;
                regionalConfigsJson = pricing.regionalConfigsJson;
                newRegionsConfigJson = pricing.newRegionsConfigJson;
                AppendLog($"[Predefined Pricing] Applied {predefinedConfigs.Count} worldwide regional configs from 172-Region Tax Reference CSV for '{entry.productId}' (Tag: {entry.priceTag.ToTagName()} - VN: {IAPRegionalPricingDatabase.GetFormattedPrice("VN", entry.priceTag)}, US: ${entry.priceUsd:F2} USD).");
            }
            else if (_autoConvertAllRegions)
            {
                UpdateUnitsAndNanos(entry);
                pricing = await GetOrFetchRegionalPricingAsync(entry.priceUnits, entry.priceNanos, bearerToken);
                if (!string.IsNullOrEmpty(pricing.regionalConfigsJson))
                {
                    regionalConfigsJson = pricing.regionalConfigsJson;
                    newRegionsConfigJson = pricing.newRegionsConfigJson;
                    AppendLog($"[Pricing] Applied {pricing.regionCount} worldwide regional configs for '{entry.productId}' (${entry.priceUsd:F2} USD).");
                }
            }

            // Retain any existing regions from Play Console (e.g. RU) that cannot be removed once added
            if (remoteRegions != null && remoteRegions.Count > 0 && pricing.regions != null)
            {
                for (int r = 0; r < remoteRegions.Count; r++)
                {
                    RegionalConfig rem = remoteRegions[r];
                    if (!pricing.regions.Exists(x => string.Equals(x.regionCode, rem.regionCode, StringComparison.OrdinalIgnoreCase)))
                    {
                        pricing.regions.Add(rem);
                        AppendLog($"[Preserve Region] Retaining existing region '{rem.regionCode}' ({rem.units} {rem.currencyCode}) on '{entry.productId}' to satisfy Play Console immutability rules.");
                    }
                }
                regionalConfigsJson = BuildRegionalConfigsJson(pricing.regions);
                pricing.regionalConfigsJson = regionalConfigsJson;
                pricing.regionCount = pricing.regions.Count;
            }

            // PATCH https://androidpublisher.googleapis.com/androidpublisher/v3/applications/{packageName}/onetimeproducts/{productId}
            string patchUrl =
                $"{AndroidPublisherBaseUrl}/{Uri.EscapeDataString(_packageName)}/onetimeproducts/{Uri.EscapeDataString(entry.productId)}" +
                $"?allowMissing={allowMissingParam}&regionsVersion.version={regionsVerParam}&updateMask={updateMaskParam}";

            string jsonPayload = BuildOneTimeProductJson(entry, regionalConfigsJson, newRegionsConfigJson);
            AppendLog($"PATCH '{entry.productId}' (purchaseOptionId='{entry.purchaseOptionId}') -> {patchUrl}");

            HttpResponseMessage patchResp = await SendPatchRequestAsync(patchUrl, jsonPayload, bearerToken);
            string patchBody = await patchResp.Content.ReadAsStringAsync();

            // Self-healing retry loop: handles purchaseOptionId mismatches, unbillable regions, and currency mismatches
            int autoFixAttempts = 0;
            const int maxAutoFixAttempts = 20;

            while (!patchResp.IsSuccessStatusCode && autoFixAttempts < maxAutoFixAttempts)
            {
                autoFixAttempts++;

                // Auto-recovery 1: If Play Console reports "Product must list all of its existing purchase options. Missing: <optionId>",
                // automatically adopt that purchaseOptionId and retry the PATCH immediately.
                Match missingMatch = Regex.Match(patchBody, @"Missing:\s*([a-z0-9\-]+)", RegexOptions.IgnoreCase);
                if (missingMatch.Success && !string.IsNullOrEmpty(missingMatch.Groups[1].Value))
                {
                    string detectedOptionId = missingMatch.Groups[1].Value.Trim();
                    if (!string.Equals(entry.purchaseOptionId, detectedOptionId, StringComparison.Ordinal))
                    {
                        entry.purchaseOptionId = detectedOptionId;
                        AppendLog($"[Auto-Fix] Play Console requires existing purchaseOptionId='{detectedOptionId}' for '{entry.productId}'. Retrying PATCH...");
                        jsonPayload = BuildOneTimeProductJson(entry, regionalConfigsJson, newRegionsConfigJson);
                        patchResp = await SendPatchRequestAsync(patchUrl, jsonPayload, bearerToken);
                        patchBody = await patchResp.Content.ReadAsStringAsync();
                        continue;
                    }
                }

                // Auto-recovery 2: If Play Console reports that a region is not billable (e.g. "Region code ET is not billable at the specified regions version 2025/01.")
                Match notBillableMatch = Regex.Match(
                    patchBody,
                    @"Region code\s+([A-Z]{2})\s+is not billable",
                    RegexOptions.IgnoreCase);

                if (notBillableMatch.Success && pricing.regions != null && pricing.regions.Count > 0)
                {
                    string badRegion = notBillableMatch.Groups[1].Value.ToUpperInvariant();
                    AppendLog($"[Auto-Fix] Region '{badRegion}' is not billable on Google Play. Removing '{badRegion}' and retrying PATCH...");
                    KnownUnbillableRegions.Add(badRegion);
                    pricing.regions.RemoveAll(x => string.Equals(x.regionCode, badRegion, StringComparison.OrdinalIgnoreCase));
                    regionalConfigsJson = BuildRegionalConfigsJson(pricing.regions);
                    pricing.regionalConfigsJson = regionalConfigsJson;
                    pricing.regionCount = pricing.regions.Count;
                    string cacheKey = $"USD_{entry.priceUnits}_{entry.priceNanos}";
                    _regionalConfigsCache[cacheKey] = pricing;

                    jsonPayload = BuildOneTimeProductJson(entry, regionalConfigsJson, newRegionsConfigJson);
                    patchResp = await SendPatchRequestAsync(patchUrl, jsonPayload, bearerToken);
                    patchBody = await patchResp.Content.ReadAsStringAsync();
                    continue;
                }

                // Auto-recovery 3: If Play Console reports an unexpected currency for a region (e.g. "Expected BGN but got EUR")
                Match currMismatchMatch = Regex.Match(
                    patchBody,
                    @"Invalid currency for region code\s+([A-Z]{2})\s+at the specified regions version[^\.]*\.\s+Expected\s+([A-Z]{3})\s+but got\s+([A-Z]{3})",
                    RegexOptions.IgnoreCase);

                if (currMismatchMatch.Success && pricing.regions != null && pricing.regions.Count > 0)
                {
                    string badRegion = currMismatchMatch.Groups[1].Value.ToUpperInvariant();
                    string expectedCurr = currMismatchMatch.Groups[2].Value.ToUpperInvariant();
                    string gotCurr = currMismatchMatch.Groups[3].Value.ToUpperInvariant();

                    AppendLog($"[Auto-Fix] Correcting region '{badRegion}' currency from {gotCurr} to {expectedCurr} and retrying PATCH...");

                    bool found = false;
                    for (int r = 0; r < pricing.regions.Count; r++)
                    {
                        if (string.Equals(pricing.regions[r].regionCode, badRegion, StringComparison.OrdinalIgnoreCase))
                        {
                            RegionalConfig cfg = pricing.regions[r];
                            cfg.currencyCode = expectedCurr;
                            if (badRegion == "BG" && expectedCurr == "BGN")
                            {
                                double eurTotal = double.Parse(cfg.units, CultureInfo.InvariantCulture) + (cfg.nanos / 1_000_000_000.0);
                                double bgnTotal = eurTotal * 1.95583;
                                cfg.units = ((long)Math.Floor(bgnTotal)).ToString(CultureInfo.InvariantCulture);
                                cfg.nanos = (long)Math.Round((bgnTotal - Math.Floor(bgnTotal)) * 1_000_000_000.0);
                            }
                            pricing.regions[r] = cfg;
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        pricing.regions.RemoveAll(x => string.Equals(x.regionCode, badRegion, StringComparison.OrdinalIgnoreCase));
                    }

                    regionalConfigsJson = BuildRegionalConfigsJson(pricing.regions);
                    pricing.regionalConfigsJson = regionalConfigsJson;
                    pricing.regionCount = pricing.regions.Count;
                    string cacheKey = $"USD_{entry.priceUnits}_{entry.priceNanos}";
                    _regionalConfigsCache[cacheKey] = pricing;

                    jsonPayload = BuildOneTimeProductJson(entry, regionalConfigsJson, newRegionsConfigJson);
                    patchResp = await SendPatchRequestAsync(patchUrl, jsonPayload, bearerToken);
                    patchBody = await patchResp.Content.ReadAsStringAsync();

                    // If it still fails on badRegion, drop that region and retry so the rest of the world succeeds
                    if (!patchResp.IsSuccessStatusCode && Regex.IsMatch(patchBody, $@"\b{Regex.Escape(badRegion)}\b"))
                    {
                        AppendLog($"[Auto-Fix] Dropping problematic region '{badRegion}' from configs and retrying...");
                        pricing.regions.RemoveAll(x => string.Equals(x.regionCode, badRegion, StringComparison.OrdinalIgnoreCase));
                        regionalConfigsJson = BuildRegionalConfigsJson(pricing.regions);
                        pricing.regionalConfigsJson = regionalConfigsJson;
                        _regionalConfigsCache[cacheKey] = pricing;

                        jsonPayload = BuildOneTimeProductJson(entry, regionalConfigsJson, newRegionsConfigJson);
                        patchResp = await SendPatchRequestAsync(patchUrl, jsonPayload, bearerToken);
                        patchBody = await patchResp.Content.ReadAsStringAsync();
                    }
                    continue;
                }

                // Auto-recovery 4: If Play Console reports "Cannot remove region once it has been added: <regionCode>",
                // restore that region into pricing.regions so Google Play doesn't block the PATCH.
                Match cannotRemoveMatch = Regex.Match(
                    patchBody,
                    @"Cannot remove region once it has been added:\s*([A-Z]{2})",
                    RegexOptions.IgnoreCase);

                if (cannotRemoveMatch.Success && pricing.regions != null)
                {
                    string missingRegion = cannotRemoveMatch.Groups[1].Value.ToUpperInvariant();
                    AppendLog($"[Auto-Fix] Play Console requires retaining existing region '{missingRegion}'. Restoring '{missingRegion}' and retrying PATCH...");

                    RegionalConfig restored = default;
                    bool foundInRemote = false;
                    if (remoteRegions != null)
                    {
                        for (int r = 0; r < remoteRegions.Count; r++)
                        {
                            if (string.Equals(remoteRegions[r].regionCode, missingRegion, StringComparison.OrdinalIgnoreCase))
                            {
                                restored = remoteRegions[r];
                                foundInRemote = true;
                                break;
                            }
                        }
                    }

                    if (!foundInRemote)
                    {
                        string fallbackCurr = missingRegion == "RU" ? "RUB" : "USD";
                        string fallbackUnits = missingRegion == "RU" ? "99" : entry.priceUnits.ToString(CultureInfo.InvariantCulture);
                        restored = new RegionalConfig
                        {
                            regionCode = missingRegion,
                            currencyCode = fallbackCurr,
                            units = fallbackUnits,
                            nanos = 0
                        };
                    }

                    pricing.regions.RemoveAll(x => string.Equals(x.regionCode, missingRegion, StringComparison.OrdinalIgnoreCase));
                    pricing.regions.Add(restored);
                    regionalConfigsJson = BuildRegionalConfigsJson(pricing.regions);
                    pricing.regionalConfigsJson = regionalConfigsJson;
                    pricing.regionCount = pricing.regions.Count;
                    string cacheKey = $"USD_{entry.priceUnits}_{entry.priceNanos}";
                    _regionalConfigsCache[cacheKey] = pricing;

                    jsonPayload = BuildOneTimeProductJson(entry, regionalConfigsJson, newRegionsConfigJson);
                    patchResp = await SendPatchRequestAsync(patchUrl, jsonPayload, bearerToken);
                    patchBody = await patchResp.Content.ReadAsStringAsync();
                    continue;
                }

                // If no recognizable error pattern matched, break
                break;
            }

            if (!patchResp.IsSuccessStatusCode)
            {
                int statusCode = (int)patchResp.StatusCode;
                entry.syncStatus = RemoteSyncStatus.Error;
                entry.statusMessage = $"HTTP {statusCode}";
                AppendLog($"[Error] PATCH failed for '{entry.productId}' (HTTP {statusCode}): {patchBody}");
                return false;
            }

            AppendLog($"[Success] Upserted OneTimeProduct '{entry.productId}' (purchaseOptionId='{entry.purchaseOptionId}') with {(_autoConvertAllRegions ? "all regions worldwide" : "default region")} via monetization.onetimeproducts.patch.");

            // Optionally activate/deactivate the purchase option via purchaseOptions:batchUpdateStates
            if (_activatePurchaseOptionAfterPatch && (entry.state == "ACTIVE" || entry.state == "INACTIVE"))
            {
                await SyncPurchaseOptionStateAsync(entry, bearerToken);
            }

            entry.syncStatus = RemoteSyncStatus.PublishedSuccess;
            entry.statusMessage = "Published OK";
            return true;
        }

        private static async Task<HttpResponseMessage> SendPatchRequestAsync(string patchUrl, string jsonPayload, string bearerToken)
        {
            using (HttpRequestMessage patchReq = new HttpRequestMessage(new HttpMethod("PATCH"), patchUrl))
            {
                patchReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
                patchReq.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
                return await SharedHttpClient.SendAsync(patchReq);
            }
        }

        private async Task SyncPurchaseOptionStateAsync(IAPReviewEntry entry, string bearerToken)
        {
            string stateUrl =
                $"{AndroidPublisherBaseUrl}/{Uri.EscapeDataString(_packageName)}/oneTimeProducts/{Uri.EscapeDataString(entry.productId)}/purchaseOptions:batchUpdateStates";
            string statePayload = BuildBatchUpdateStatesJson(entry);

            AppendLog($"POST ({entry.state}) '{entry.productId}' -> {stateUrl}");

            using (HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, stateUrl))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
                req.Content = new StringContent(statePayload, Encoding.UTF8, "application/json");

                HttpResponseMessage resp = await SharedHttpClient.SendAsync(req);
                string body = await resp.Content.ReadAsStringAsync();

                if (resp.IsSuccessStatusCode)
                {
                    AppendLog($"[State Synced] PurchaseOption '{entry.purchaseOptionId}' for '{entry.productId}' set to {entry.state}.");
                }
                else
                {
                    AppendLog($"[State Warning] batchUpdateStates returned HTTP {(int)resp.StatusCode} for '{entry.productId}': {body}");
                }
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        // Service Account RS256 JWT OAuth 2.0 Token Exchange
        // ─────────────────────────────────────────────────────────────────────

        private async Task<string> ObtainAccessTokenAsync()
        {
            if (_authMode == AuthMode.DirectBearerToken)
            {
                if (string.IsNullOrEmpty(_directAccessToken))
                {
                    AppendLog("[Auth Error] Please enter an OAuth 2.0 Bearer Access Token.");
                    return "";
                }
                return _directAccessToken.Trim();
            }

            if (!string.IsNullOrEmpty(_cachedAccessToken) && DateTime.UtcNow < _cachedTokenExpiryUtc)
            {
                return _cachedAccessToken;
            }

            if (string.IsNullOrEmpty(_serviceAccountJsonPath) || !File.Exists(_serviceAccountJsonPath))
            {
                AppendLog("[Auth Error] Service Account JSON file not found. Please select a valid .json key file.");
                return "";
            }

            string jsonContent = File.ReadAllText(_serviceAccountJsonPath, Encoding.UTF8);
            ServiceAccountKeyDto keyData = JsonUtility.FromJson<ServiceAccountKeyDto>(jsonContent);

            if (string.IsNullOrEmpty(keyData.client_email) || string.IsNullOrEmpty(keyData.private_key))
            {
                AppendLog("[Auth Error] Service Account JSON is missing 'client_email' or 'private_key'.");
                return "";
            }

            string tokenUri = string.IsNullOrEmpty(keyData.token_uri) ? DefaultTokenUri : keyData.token_uri;
            string signedJwt = CreateServiceAccountJwt(keyData.client_email, keyData.private_key, tokenUri);

            Dictionary<string, string> formFields = new Dictionary<string, string>
            {
                { "grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer" },
                { "assertion", signedJwt }
            };

            using (FormUrlEncodedContent formContent = new FormUrlEncodedContent(formFields))
            {
                HttpResponseMessage response = await SharedHttpClient.PostAsync(tokenUri, formContent);
                string responseText = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    AppendLog($"[OAuth Error] Token exchange failed (HTTP {(int)response.StatusCode}): {responseText}");
                    return "";
                }

                OAuthTokenResponseDto tokenDto = JsonUtility.FromJson<OAuthTokenResponseDto>(responseText);
                if (string.IsNullOrEmpty(tokenDto.access_token))
                {
                    AppendLog($"[OAuth Error] Token response did not contain an access_token: {responseText}");
                    return "";
                }

                _cachedAccessToken = tokenDto.access_token;
                int expiresInSeconds = tokenDto.expires_in > 120 ? tokenDto.expires_in - 60 : 3000;
                _cachedTokenExpiryUtc = DateTime.UtcNow.AddSeconds(expiresInSeconds);
                return _cachedAccessToken;
            }
        }

        private static string CreateServiceAccountJwt(string clientEmail, string pemPrivateKey, string tokenUri)
        {
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long expUnix = nowUnix + 3600;

            string headerJson = "{\"alg\":\"RS256\",\"typ\":\"JWT\"}";
            string payloadJson =
                $"{{\"iss\":\"{EscapeJson(clientEmail)}\"," +
                $"\"scope\":\"{OAuthScope}\"," +
                $"\"aud\":\"{EscapeJson(tokenUri)}\"," +
                $"\"iat\":{nowUnix}," +
                $"\"exp\":{expUnix}}}";

            string signingInput = $"{Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson))}.{Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson))}";
            byte[] pkcs8Bytes = ExtractPkcs8BytesFromPem(pemPrivateKey);
            RSAParameters rsaParams = DecodePkcs8PrivateKey(pkcs8Bytes);

            using (RSACryptoServiceProvider rsa = new RSACryptoServiceProvider())
            {
                rsa.ImportParameters(rsaParams);
                byte[] signatureBytes = rsa.SignData(
                    Encoding.ASCII.GetBytes(signingInput),
                    CryptoConfig.MapNameToOID("SHA256"));

                return $"{signingInput}.{Base64UrlEncode(signatureBytes)}";
            }
        }

        private static byte[] ExtractPkcs8BytesFromPem(string pem)
        {
            string cleaned = pem
                .Replace("-----BEGIN PRIVATE KEY-----", "")
                .Replace("-----END PRIVATE KEY-----", "")
                .Replace("-----BEGIN RSA PRIVATE KEY-----", "")
                .Replace("-----END RSA PRIVATE KEY-----", "")
                .Replace("\r", "")
                .Replace("\n", "")
                .Trim();

            return Convert.FromBase64String(cleaned);
        }

        /// <summary>
        /// Decodes a PKCS#8 (or PKCS#1) ASN.1 DER private key into RSAParameters.
        /// Unity's Mono runtime throws PlatformNotSupportedException on RSA.ImportPkcs8PrivateKey,
        /// whereas RSACryptoServiceProvider.ImportParameters(RSAParameters) works on all platforms.
        /// </summary>
        private static RSAParameters DecodePkcs8PrivateKey(byte[] derBytes)
        {
            int index = 0;

            // Outer SEQUENCE
            ExpectAsn1Tag(derBytes, ref index, 0x30);
            ReadAsn1Length(derBytes, ref index);

            // Version INTEGER
            ExpectAsn1Tag(derBytes, ref index, 0x02);
            int verLen = ReadAsn1Length(derBytes, ref index);
            index += verLen;

            // If next tag is SEQUENCE (0x30), this is PKCS#8 PrivateKeyInfo wrapping an AlgorithmIdentifier + OCTET STRING
            if (derBytes[index] == 0x30)
            {
                // Skip AlgorithmIdentifier SEQUENCE
                ExpectAsn1Tag(derBytes, ref index, 0x30);
                int algLen = ReadAsn1Length(derBytes, ref index);
                index += algLen;

                // PrivateKey OCTET STRING (0x04) containing the inner PKCS#1 RSAPrivateKey DER
                ExpectAsn1Tag(derBytes, ref index, 0x04);
                ReadAsn1Length(derBytes, ref index);

                // Inner PKCS#1 RSAPrivateKey SEQUENCE
                ExpectAsn1Tag(derBytes, ref index, 0x30);
                ReadAsn1Length(derBytes, ref index);

                // Inner Version INTEGER
                ExpectAsn1Tag(derBytes, ref index, 0x02);
                int innerVerLen = ReadAsn1Length(derBytes, ref index);
                index += innerVerLen;
            }

            byte[] modulus = ReadAsn1Integer(derBytes, ref index);
            byte[] exponent = ReadAsn1Integer(derBytes, ref index);
            byte[] d = ReadAsn1Integer(derBytes, ref index);
            byte[] p = ReadAsn1Integer(derBytes, ref index);
            byte[] q = ReadAsn1Integer(derBytes, ref index);
            byte[] dp = ReadAsn1Integer(derBytes, ref index);
            byte[] dq = ReadAsn1Integer(derBytes, ref index);
            byte[] inverseQ = ReadAsn1Integer(derBytes, ref index);

            int modSize = modulus.Length;
            int halfSize = (modSize + 1) / 2;

            return new RSAParameters
            {
                Modulus = modulus,
                Exponent = exponent,
                D = PadOrTrimBigEndian(d, modSize),
                P = PadOrTrimBigEndian(p, halfSize),
                Q = PadOrTrimBigEndian(q, halfSize),
                DP = PadOrTrimBigEndian(dp, halfSize),
                DQ = PadOrTrimBigEndian(dq, halfSize),
                InverseQ = PadOrTrimBigEndian(inverseQ, halfSize)
            };
        }

        private static void ExpectAsn1Tag(byte[] data, ref int index, byte expectedTag)
        {
            byte actual = data[index++];
            if (actual != expectedTag)
            {
                throw new CryptographicException($"Invalid ASN.1 DER private key: expected tag 0x{expectedTag:X2}, got 0x{actual:X2} at offset {index - 1}.");
            }
        }

        private static int ReadAsn1Length(byte[] data, ref int index)
        {
            int length = data[index++];
            if ((length & 0x80) == 0)
            {
                return length;
            }

            int numBytes = length & 0x7F;
            int value = 0;
            for (int i = 0; i < numBytes; i++)
            {
                value = (value << 8) | data[index++];
            }
            return value;
        }

        private static byte[] ReadAsn1Integer(byte[] data, ref int index)
        {
            ExpectAsn1Tag(data, ref index, 0x02);
            int length = ReadAsn1Length(data, ref index);

            // Strip ASN.1 sign-padding leading zero byte if present
            while (length > 1 && data[index] == 0x00)
            {
                index++;
                length--;
            }

            byte[] result = new byte[length];
            Buffer.BlockCopy(data, index, result, 0, length);
            index += length;
            return result;
        }

        private static byte[] PadOrTrimBigEndian(byte[] input, int targetLength)
        {
            if (input.Length == targetLength)
            {
                return input;
            }

            byte[] output = new byte[targetLength];
            if (input.Length > targetLength)
            {
                Buffer.BlockCopy(input, input.Length - targetLength, output, 0, targetLength);
            }
            else
            {
                Buffer.BlockCopy(input, 0, output, targetLength - input.Length, input.Length);
            }
            return output;
        }

        private static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        // ─────────────────────────────────────────────────────────────────────
        // Helpers
        // ─────────────────────────────────────────────────────────────────────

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
            Debug.Log($"[IAPReviewAndPublish] {message}");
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
    }
}
#endif
