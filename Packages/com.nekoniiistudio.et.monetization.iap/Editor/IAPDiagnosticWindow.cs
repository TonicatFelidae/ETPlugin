#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Cysharp.Threading.Tasks;
using ET.Monetization;
using UnityEditor;
using UnityEngine;

namespace ET.Monetization.Editor
{
    /// <summary>
    /// Diagnostic and testing window under ETools to initialize Unity IAP and verify catalog retrieval.
    /// Accessible via top menu: ETools -> Initialize & Check IAP.
    /// Supports UnityIAPDataAsset, GameData, or Codeless IAP catalogs via IAPCatalogAdapter.
    /// </summary>
    public class IAPDiagnosticWindow : EditorWindow
    {
        private enum DiagnosticState
        {
            Idle,
            Running,
            Success,
            Failed
        }

        private class ProductDiagnosticItem
        {
            public string ProductId;
            public UnityIAPProductType ProductType;
            public string ConfigPrice;
            public string ShelfId;
            public string StoreTitle;
            public string StorePrice;
            public bool IsAvailable;
            public bool IsRetrieved;
            public string ValidationError;
        }

        private static readonly Regex ValidProductIdRegex = new Regex(@"^[a-z0-9_.]+$", RegexOptions.Compiled);

        private DiagnosticState _state = DiagnosticState.Idle;
        private string _statusMessage = "Ready. Click 'Initialize & Check IAP Items' to begin.";
        private string _activeStoreName = "Unknown";
        private string _loadedSourceDescription = "None";
        private int _totalConfigured;
        private int _totalRetrieved;
        private Vector2 _scrollPos;
        private Vector2 _logScrollPos;
        private readonly List<ProductDiagnosticItem> _items = new List<ProductDiagnosticItem>();
        private readonly List<string> _diagnosticLogs = new List<string>();

        private bool _showAndroidChecklist = true;
        private bool _showLogs = true;

        [MenuItem("ETools/Initialize & Check IAP", priority = 20)]
        public static void ShowWindow()
        {
            var window = GetWindow<IAPDiagnosticWindow>("IAP Diagnostics");
            window.minSize = new Vector2(850f, 620f);
            window.Show();
        }

        private void OnEnable()
        {
            LoadAndInspectCatalog();
        }

        private void OnGUI()
        {
            DrawHeader();
            EditorGUILayout.Space(6f);

            DrawIndicatorBox();
            EditorGUILayout.Space(6f);

            DrawControls();
            EditorGUILayout.Space(8f);

            _scrollPos = EditorGUILayout.BeginScrollView(_scrollPos);

            DrawCatalogTable();
            EditorGUILayout.Space(10f);

            if (_showAndroidChecklist)
            {
                DrawAndroidChecklist();
                EditorGUILayout.Space(10f);
            }

            if (_showLogs)
            {
                DrawLogSection();
            }

            EditorGUILayout.EndScrollView();
        }

        private void DrawHeader()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("ETools: IAP Initialization & Catalog Diagnostic", EditorStyles.boldLabel);
            EditorGUILayout.LabelField($"Initializes Unity IAP, fetches store metadata, and verifies product definitions (Source: {_loadedSourceDescription}).", EditorStyles.miniLabel);

            string pkg = PlayerSettings.GetApplicationIdentifier(BuildTargetGroup.Android);
            int vCode = PlayerSettings.Android.bundleVersionCode;
            EditorGUILayout.LabelField($"Target Package: {pkg}  |  Android Version Code: {vCode}  |  Unity Target Store: {_activeStoreName}", EditorStyles.miniBoldLabel);
            EditorGUILayout.EndVertical();
        }

        private void DrawIndicatorBox()
        {
            Color prevColor = GUI.backgroundColor;
            string title;

            switch (_state)
            {
                case DiagnosticState.Success:
                    GUI.backgroundColor = new Color(0.6f, 1f, 0.6f);
                    title = $"[SUCCESS] IAP Store Initialized & Products Retrieved ({_totalRetrieved}/{_totalConfigured})";
                    break;
                case DiagnosticState.Failed:
                    GUI.backgroundColor = new Color(1f, 0.6f, 0.6f);
                    title = "[FAILED] IAP Initialization Failed";
                    break;
                case DiagnosticState.Running:
                    GUI.backgroundColor = new Color(1f, 0.9f, 0.5f);
                    title = "[IN PROGRESS] Initializing Unity IAP and fetching products...";
                    break;
                default:
                    GUI.backgroundColor = new Color(0.9f, 0.9f, 0.9f);
                    title = "[IDLE] Catalog Loaded. Ready to test initialization.";
                    break;
            }

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
            EditorGUILayout.LabelField(_statusMessage, EditorStyles.wordWrappedLabel);
            EditorGUILayout.EndVertical();

            GUI.backgroundColor = prevColor;
        }

        private void DrawControls()
        {
            EditorGUILayout.BeginHorizontal();

            GUI.enabled = _state != DiagnosticState.Running;
            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.3f, 0.85f, 0.45f);

            if (GUILayout.Button("Initialize & Check IAP Items", GUILayout.Height(32f), GUILayout.Width(240f)))
            {
                RunDiagnosticAsync().Forget();
            }

            GUI.backgroundColor = prevBg;

            if (GUILayout.Button("Reload Catalog", GUILayout.Height(32f), GUILayout.Width(140f)))
            {
                LoadAndInspectCatalog();
            }

            if (GUILayout.Button("Ping Catalog Asset", GUILayout.Height(32f), GUILayout.Width(160f)))
            {
                var dataAsset = IAPCatalogAdapter.FindUnityIAPDataAsset(out _);
                if (dataAsset != null)
                {
                    EditorGUIUtility.PingObject(dataAsset);
                    Selection.activeObject = dataAsset;
                }
                else
                {
                    ShowNotification(new GUIContent(_loadedSourceDescription));
                }
            }

            GUI.enabled = true;

            GUILayout.FlexibleSpace();
            _showAndroidChecklist = GUILayout.Toggle(_showAndroidChecklist, "Android Checklist", EditorStyles.miniButton);
            _showLogs = GUILayout.Toggle(_showLogs, "Diagnostic Log", EditorStyles.miniButton);

            EditorGUILayout.EndHorizontal();
        }

        private void DrawCatalogTable()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField($"Configured Products Catalog ({_items.Count} items)", EditorStyles.boldLabel);

            // Header
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            GUILayout.Label("Status", EditorStyles.miniBoldLabel, GUILayout.Width(55f));
            GUILayout.Label("Product ID (SKU)", EditorStyles.miniBoldLabel, GUILayout.Width(160f));
            GUILayout.Label("Type", EditorStyles.miniBoldLabel, GUILayout.Width(110f));
            GUILayout.Label("Shelf", EditorStyles.miniBoldLabel, GUILayout.Width(110f));
            GUILayout.Label("Config Price", EditorStyles.miniBoldLabel, GUILayout.Width(85f));
            GUILayout.Label("Store Price", EditorStyles.miniBoldLabel, GUILayout.Width(95f));
            GUILayout.Label("Store Title", EditorStyles.miniBoldLabel, GUILayout.Width(140f));
            GUILayout.Label("Available", EditorStyles.miniBoldLabel, GUILayout.Width(65f));
            EditorGUILayout.EndHorizontal();

            for (int i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                EditorGUILayout.BeginHorizontal();

                string statusIcon = !string.IsNullOrEmpty(item.ValidationError)
                    ? "❌ Invalid"
                    : (item.IsRetrieved ? "✅ Ready" : (_state == DiagnosticState.Success ? "⚠️ Missing" : "⏳ Pending"));

                GUILayout.Label(statusIcon, EditorStyles.miniLabel, GUILayout.Width(55f));
                GUILayout.Label(item.ProductId, EditorStyles.miniBoldLabel, GUILayout.Width(160f));
                GUILayout.Label(item.ProductType.ToString(), EditorStyles.miniLabel, GUILayout.Width(110f));
                GUILayout.Label(item.ShelfId, EditorStyles.miniLabel, GUILayout.Width(110f));
                GUILayout.Label(item.ConfigPrice, EditorStyles.miniLabel, GUILayout.Width(85f));
                GUILayout.Label(string.IsNullOrEmpty(item.StorePrice) ? "-" : item.StorePrice, EditorStyles.miniLabel, GUILayout.Width(95f));
                GUILayout.Label(string.IsNullOrEmpty(item.StoreTitle) ? "-" : item.StoreTitle, EditorStyles.miniLabel, GUILayout.Width(140f));
                GUILayout.Label(item.IsAvailable ? "Yes" : "No", EditorStyles.miniLabel, GUILayout.Width(65f));

                EditorGUILayout.EndHorizontal();

                if (!string.IsNullOrEmpty(item.ValidationError))
                {
                    EditorGUILayout.HelpBox($"[{item.ProductId}] {item.ValidationError}", MessageType.Error);
                }
            }

            if (_items.Count == 0)
            {
                EditorGUILayout.HelpBox($"No products configured. Load from a UnityIAPDataAsset or GameData.", MessageType.Warning);
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawAndroidChecklist()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Google Play Internal Testing & Store Check Guide", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "When testing in Unity Editor, Unity IAP uses 'FakeStore' to validate catalog IDs, prices, and event callbacks.\n" +
                "When testing on physical Android devices, Google Play Billing requires the following 5 requirements to return products:",
                MessageType.Info);

            EditorGUILayout.LabelField("1. Google Play Console Products: Must be 'Active' (not Inactive/Draft).", EditorStyles.miniLabel);
            EditorGUILayout.LabelField("2. Installation Source: App MUST be installed via Google Play Store app via Internal Testing link (DO NOT sideload via USB).", EditorStyles.miniLabel);
            EditorGUILayout.LabelField("3. Opt-in Web Link: The tester must open 'https://play.google.com/apps/testing/<package_name>' and tap 'Become a tester'.", EditorStyles.miniLabel);
            EditorGUILayout.LabelField("4. License Testing: Tester's Gmail must be listed in Play Console -> Setup -> License testing with 'RESPOND_NORMALLY'.", EditorStyles.miniLabel);
            EditorGUILayout.LabelField("5. Device Cache: If previously queried with 0 items, clear cache on Android: Settings -> Apps -> Google Play Store -> Clear Storage & Cache.", EditorStyles.miniLabel);
            EditorGUILayout.EndVertical();
        }

        private void DrawLogSection()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("Diagnostic Logs", EditorStyles.boldLabel);
            if (GUILayout.Button("Clear Logs", EditorStyles.miniButton, GUILayout.Width(80f)))
            {
                _diagnosticLogs.Clear();
            }
            EditorGUILayout.EndHorizontal();

            _logScrollPos = EditorGUILayout.BeginScrollView(_logScrollPos, GUILayout.Height(130f));
            for (int i = 0; i < _diagnosticLogs.Count; i++)
            {
                EditorGUILayout.SelectableLabel(_diagnosticLogs[i], EditorStyles.miniLabel, GUILayout.Height(16f));
            }
            EditorGUILayout.EndScrollView();

            EditorGUILayout.EndVertical();
        }

        private void LoadAndInspectCatalog()
        {
            _items.Clear();
            _diagnosticLogs.Clear();

            var catalogItems = IAPCatalogAdapter.LoadCatalogItems(out string sourceDesc);
            _loadedSourceDescription = sourceDesc;

            if (catalogItems == null || catalogItems.Count == 0)
            {
                _state = DiagnosticState.Failed;
                _statusMessage = $"Could not find any configured IAP products. Source: {sourceDesc}";
                Log($"[Warning] {_statusMessage}");
                return;
            }

            var seenSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < catalogItems.Count; i++)
            {
                var it = catalogItems[i];
                string sku = it.productId;

                var diagItem = new ProductDiagnosticItem
                {
                    ProductId = sku,
                    ProductType = it.isConsumable ? UnityIAPProductType.Consumable : UnityIAPProductType.NonConsumable,
                    ConfigPrice = it.defaultPriceString,
                    ShelfId = it.shelfId,
                    StorePrice = "",
                    StoreTitle = "",
                    IsAvailable = false,
                    IsRetrieved = false
                };

                if (!ValidProductIdRegex.IsMatch(sku))
                {
                    diagItem.ValidationError = "ID contains invalid characters. Use lowercase letters, digits, underscores, or dots.";
                }
                else if (!seenSkus.Add(sku))
                {
                    diagItem.ValidationError = "Duplicate product ID detected.";
                }

                _items.Add(diagItem);
            }

            _totalConfigured = _items.Count;
            _totalRetrieved = 0;
            _state = DiagnosticState.Idle;
            _statusMessage = $"Loaded {_totalConfigured} products from {sourceDesc}. Ready to test initialization.";
            Log($"[Catalog] Loaded {_totalConfigured} products from {sourceDesc}.");
        }

        private async UniTaskVoid RunDiagnosticAsync()
        {
            LoadAndInspectCatalog();

            _state = DiagnosticState.Running;
            _statusMessage = "Initializing Unity IAP store...";
            Repaint();

            var catalogItems = IAPCatalogAdapter.LoadCatalogItems(out string sourceDesc);
            if (catalogItems == null || catalogItems.Count == 0)
            {
                _state = DiagnosticState.Failed;
                _statusMessage = "Failed to load IAP catalog.";
                Log($"[Error] {_statusMessage}");
                Repaint();
                return;
            }

            var iapData = IAPCatalogAdapter.BuildIAPData(catalogItems);
            iapData.AutoInitializeUnityGamingServices = Application.isPlaying;
            iapData.AutoInitialize = false;

            Log($"[Init] Starting UnityIAPManager with {iapData.Products.Count} products from {sourceDesc}...");

            var manager = new UnityIAPManager(iapData);
            _activeStoreName = "FakeStore (Editor)";

            var initTcs = new UniTaskCompletionSource<bool>();
            string failReason = null;

            manager.OnInitialized += () =>
            {
                Log("[Init] UnityIAPManager.OnInitialized event received.");
                initTcs.TrySetResult(true);
            };

            manager.OnInitializeFailed += reason =>
            {
                failReason = reason;
                Log($"[Init] UnityIAPManager.OnInitializeFailed event received: {reason}");
                initTcs.TrySetResult(false);
            };

            manager.OnProductsFetched += products =>
            {
                Log($"[Fetch] OnProductsFetched received: {products.Count} products.");
                ApplyRetrievedProducts(products);
            };

            manager.Initialize();

            bool isSuccess = false;
            try
            {
                var timeoutTask = UniTask.Delay(TimeSpan.FromSeconds(8));
                var (hasResultLeft, result) = await UniTask.WhenAny(initTcs.Task, timeoutTask);

                if (hasResultLeft)
                {
                    isSuccess = result;
                }
                else
                {
                    failReason = "Initialization timed out after 8 seconds.";
                    Log($"[Init] {failReason}");
                }
            }
            catch (Exception ex)
            {
                failReason = ex.Message;
                Log($"[Exception] {ex.Message}");
            }

            if (isSuccess)
            {
                var fetched = manager.GetAllProducts();
                ApplyRetrievedProducts(fetched);

                _state = DiagnosticState.Success;
                _statusMessage = $"Store successfully initialized! Retrieved {_totalRetrieved}/{_totalConfigured} products.";
                Log($"[Success] {_statusMessage}");
            }
            else
            {
                _state = DiagnosticState.Failed;
                _statusMessage = $"Store initialization failed: {failReason ?? "Unknown error"}";
                Log($"[Failed] {_statusMessage}");
            }

            Repaint();
        }

        private void ApplyRetrievedProducts(IReadOnlyList<UnityIAPProductMetadata> products)
        {
            if (products == null) return;

            var map = new Dictionary<string, UnityIAPProductMetadata>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < products.Count; i++)
            {
                map[products[i].ProductId] = products[i];
            }

            int count = 0;
            for (int i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                if (map.TryGetValue(item.ProductId, out var meta))
                {
                    item.IsRetrieved = true;
                    item.IsAvailable = meta.IsAvailableToPurchase;
                    item.StorePrice = meta.LocalizedPriceString;
                    item.StoreTitle = meta.LocalizedTitle;
                    count++;
                }
            }

            _totalRetrieved = count;
            Repaint();
        }

        private void Log(string message)
        {
            string ts = DateTime.Now.ToString("HH:mm:ss");
            _diagnosticLogs.Add($"[{ts}] {message}");
            if (_diagnosticLogs.Count > 100)
            {
                _diagnosticLogs.RemoveAt(0);
            }
        }
    }
}
#endif
