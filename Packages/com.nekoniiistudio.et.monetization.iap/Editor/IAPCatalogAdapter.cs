#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace ET.Monetization.Editor
{
    /// <summary>
    /// Uniform in-memory representation of an IAP catalog item for Editor tools.
    /// Decouples store publishing and diagnostics from specific project data models
    /// (e.g. UnityIAPDataAsset, GameData, or Codeless IAPProductCatalog.json).
    /// </summary>
    [Serializable]
    public class IAPCatalogItem
    {
        public string shelfId = "";
        public string productId = "";
        public Sprite icon;
        public bool isConsumable = true;
        public IAPPriceTag priceTag = IAPPriceTag.tag_0_99;
        public float priceUsd = 0.99f;
        public string defaultPriceString = "$0.99";
        public string defaultTitle = "";
        public string defaultDescription = "";
    }

    /// <summary>
    /// Universal catalog adapter that discovers, reads, and saves IAP product definitions across:
    /// 1. UnityIAPDataAsset (native ET package ScriptableObject)
    /// 2. GameData (via reflection for games that organize IAP shelves inside GameData)
    /// 3. IAPProductCatalog.json (Unity Codeless IAP catalog)
    /// </summary>
    public static class IAPCatalogAdapter
    {
        private enum DataSourceKind
        {
            None,
            UnityIAPDataAsset,
            GameData,
            CodelessJson
        }

        private static DataSourceKind _lastSourceKind = DataSourceKind.None;
        private static string _lastSourcePath = "";

        /// <summary>
        /// Loads catalog items from the best available data source in the current project.
        /// </summary>
        public static List<IAPCatalogItem> LoadCatalogItems(out string sourceDescription)
        {
            var result = new List<IAPCatalogItem>();
            sourceDescription = "None";

            // 1. Try UnityIAPDataAsset first
            var dataAsset = FindUnityIAPDataAsset(out string dataAssetPath);
            if (dataAsset != null && dataAsset.data?.Products != null && dataAsset.data.Products.Count > 0)
            {
                _lastSourceKind = DataSourceKind.UnityIAPDataAsset;
                _lastSourcePath = dataAssetPath;
                sourceDescription = $"UnityIAPDataAsset ('{dataAssetPath}')";

                var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < dataAsset.data.Products.Count; i++)
                {
                    var p = dataAsset.data.Products[i];
                    if (p == null || string.IsNullOrEmpty(p.productId) || !seenIds.Add(p.productId)) continue;

                    result.Add(new IAPCatalogItem
                    {
                        shelfId = "Catalog",
                        productId = p.productId,
                        icon = null,
                        isConsumable = p.productType == UnityIAPProductType.Consumable,
                        priceTag = p.priceTag,
                        priceUsd = p.priceTag.ToUsd(),
                        defaultPriceString = !string.IsNullOrEmpty(p.defaultPriceString) ? p.defaultPriceString : $"${p.priceTag.ToUsd():0.00}",
                        defaultTitle = !string.IsNullOrEmpty(p.defaultTitle) ? p.defaultTitle : p.productId,
                        defaultDescription = !string.IsNullOrEmpty(p.defaultDescription) ? p.defaultDescription : $"In-game purchase for {p.productId}"
                    });
                }

                if (result.Count > 0) return result;
            }

            // 2. Try GameData (via reflection to avoid compile-time coupling)
            var gameDataObj = FindGameDataAsset(out string gameDataPath);
            if (gameDataObj != null)
            {
                var gameDataItems = ExtractItemsFromGameData(gameDataObj);
                if (gameDataItems != null && gameDataItems.Count > 0)
                {
                    _lastSourceKind = DataSourceKind.GameData;
                    _lastSourcePath = gameDataPath;
                    sourceDescription = $"GameData ('{gameDataPath}')";
                    return gameDataItems;
                }
            }

            // 3. Try Codeless IAP catalog (Resources/IAPProductCatalog.json)
            var codelessItems = ExtractItemsFromCodelessJson(out string codelessPath);
            if (codelessItems != null && codelessItems.Count > 0)
            {
                _lastSourceKind = DataSourceKind.CodelessJson;
                _lastSourcePath = codelessPath;
                sourceDescription = $"IAPProductCatalog.json ('{codelessPath}')";
                return codelessItems;
            }

            sourceDescription = "No IAP catalog asset found (UnityIAPDataAsset or GameData).";
            return result;
        }

        /// <summary>
        /// Saves updated catalog items back to the active data source.
        /// </summary>
        public static bool SaveCatalogItems(IReadOnlyList<IAPCatalogItem> items, out string statusMessage)
        {
            if (items == null || items.Count == 0)
            {
                statusMessage = "No items to save.";
                return false;
            }

            // Save to UnityIAPDataAsset if active or exists
            if (_lastSourceKind == DataSourceKind.UnityIAPDataAsset || FindUnityIAPDataAsset(out _) != null)
            {
                var dataAsset = FindUnityIAPDataAsset(out string path);
                if (dataAsset != null)
                {
                    if (dataAsset.data == null) dataAsset.data = new UnityIAPData();
                    if (dataAsset.data.Products == null) dataAsset.data.Products = new List<UnityIAPProductEntry>();

                    int updated = 0;
                    for (int i = 0; i < items.Count; i++)
                    {
                        var it = items[i];
                        var existing = dataAsset.data.Products.Find(p => string.Equals(p.productId, it.productId, StringComparison.OrdinalIgnoreCase));
                        if (existing != null)
                        {
                            existing.priceTag = it.priceTag;
                            existing.defaultTitle = it.defaultTitle;
                            existing.defaultDescription = it.defaultDescription;
                            existing.defaultPriceString = it.defaultPriceString;
                            existing.productType = it.isConsumable ? UnityIAPProductType.Consumable : UnityIAPProductType.NonConsumable;
                            updated++;
                        }
                        else
                        {
                            dataAsset.data.Products.Add(new UnityIAPProductEntry
                            {
                                productId = it.productId,
                                productType = it.isConsumable ? UnityIAPProductType.Consumable : UnityIAPProductType.NonConsumable,
                                priceTag = it.priceTag,
                                defaultTitle = it.defaultTitle,
                                defaultDescription = it.defaultDescription,
                                defaultPriceString = it.defaultPriceString
                            });
                            updated++;
                        }
                    }

                    EditorUtility.SetDirty(dataAsset);
                    AssetDatabase.SaveAssets();
                    statusMessage = $"Saved {updated} product(s) to UnityIAPDataAsset at '{path}'.";
                    return true;
                }
            }

            // Save to GameData via reflection if active
            var gameDataObj = FindGameDataAsset(out string gdPath);
            if (gameDataObj != null)
            {
                int updated = UpdateGameDataViaReflection(gameDataObj, items);
                EditorUtility.SetDirty(gameDataObj);
                AssetDatabase.SaveAssets();
                statusMessage = $"Saved {updated} product(s) to GameData at '{gdPath}'.";
                return true;
            }

            statusMessage = "No writable IAP asset found to save into.";
            return false;
        }

        /// <summary>
        /// Converts a list of IAPCatalogItem into a UnityIAPData configuration for runtime/diagnostic use.
        /// </summary>
        public static UnityIAPData BuildIAPData(IReadOnlyList<IAPCatalogItem> items)
        {
            var data = new UnityIAPData
            {
                AutoInitialize = false,
                AutoInitializeUnityGamingServices = Application.isPlaying,
                Products = new List<UnityIAPProductEntry>()
            };

            if (items == null) return data;

            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                data.Products.Add(new UnityIAPProductEntry
                {
                    productId = it.productId,
                    productType = it.isConsumable ? UnityIAPProductType.Consumable : UnityIAPProductType.NonConsumable,
                    priceTag = it.priceTag,
                    defaultPriceString = it.defaultPriceString,
                    defaultTitle = it.defaultTitle,
                    defaultDescription = it.defaultDescription,
                    refPlayerPrefs = it.isConsumable ? Array.Empty<string>() : new[] { $"IAP_OWNED_{it.productId.ToUpperInvariant()}" }
                });
            }

            data.RebuildLookup();
            return data;
        }

        // ─────────────────────────────────────────────────────────────────────
        // UnityIAPDataAsset Finders
        // ─────────────────────────────────────────────────────────────────────

        public static UnityIAPDataAsset FindUnityIAPDataAsset(out string assetPath)
        {
            assetPath = "";
            string[] guids = AssetDatabase.FindAssets("t:UnityIAPDataAsset");
            if (guids != null && guids.Length > 0)
            {
                assetPath = AssetDatabase.GUIDToAssetPath(guids[0]);
                return AssetDatabase.LoadAssetAtPath<UnityIAPDataAsset>(assetPath);
            }
            return null;
        }

        public static UnityIAPDataAsset CreateDefaultDataAsset(string targetFolder = "Assets")
        {
            if (!Directory.Exists(targetFolder))
            {
                Directory.CreateDirectory(targetFolder);
            }

            string assetPath = Path.Combine(targetFolder, "UnityIAPData.asset").Replace("\\", "/");
            var asset = ScriptableObject.CreateInstance<UnityIAPDataAsset>();
            AssetDatabase.CreateAsset(asset, assetPath);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            return asset;
        }

        // ─────────────────────────────────────────────────────────────────────
        // Reflection for GameData
        // ─────────────────────────────────────────────────────────────────────

        private static ScriptableObject FindGameDataAsset(out string assetPath)
        {
            assetPath = "";
            string preferredPath = "Assets/Game/___Data___/GameData.asset";
            var direct = AssetDatabase.LoadAssetAtPath<ScriptableObject>(preferredPath);
            if (direct != null && direct.GetType().Name.Contains("GameData"))
            {
                assetPath = preferredPath;
                return direct;
            }

            string[] guids = AssetDatabase.FindAssets("t:ScriptableObject GameData");
            if (guids != null && guids.Length > 0)
            {
                for (int i = 0; i < guids.Length; i++)
                {
                    string p = AssetDatabase.GUIDToAssetPath(guids[i]);
                    var obj = AssetDatabase.LoadAssetAtPath<ScriptableObject>(p);
                    if (obj != null && obj.GetType().Name.Equals("GameData", StringComparison.OrdinalIgnoreCase))
                    {
                        assetPath = p;
                        return obj;
                    }
                }
            }
            return null;
        }

        private static List<IAPCatalogItem> ExtractItemsFromGameData(ScriptableObject gameDataObj)
        {
            var result = new List<IAPCatalogItem>();
            if (gameDataObj == null) return result;

            Type type = gameDataObj.GetType();
            MethodInfo getShelvesMethod = type.GetMethod("GetShopShelves", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            IEnumerable shelvesEnum = null;

            if (getShelvesMethod != null)
            {
                shelvesEnum = getShelvesMethod.Invoke(gameDataObj, null) as IEnumerable;
            }
            else
            {
                FieldInfo field = type.GetField("shopShelves", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field != null) shelvesEnum = field.GetValue(gameDataObj) as IEnumerable;
            }

            if (shelvesEnum == null) return result;

            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var shelf in shelvesEnum)
            {
                if (shelf == null) continue;
                Type shelfType = shelf.GetType();
                string shelfId = (shelfType.GetField("shelfId")?.GetValue(shelf) as string) ?? "Shop";

                FieldInfo itemsField = shelfType.GetField("items");
                if (itemsField == null) continue;

                var itemsArray = itemsField.GetValue(shelf) as IEnumerable;
                if (itemsArray == null) continue;

                foreach (var item in itemsArray)
                {
                    if (item == null) continue;
                    Type itemType = item.GetType();

                    string prodId = (itemType.GetProperty("ProductId")?.GetValue(item) as string) ??
                                    (itemType.GetField("productId")?.GetValue(item) as string);

                    if (string.IsNullOrEmpty(prodId) || !seenIds.Add(prodId)) continue;

                    IAPPriceTag priceTag = IAPPriceTag.tag_0_99;
                    var tagProp = itemType.GetProperty("PriceTag");
                    if (tagProp != null && tagProp.PropertyType == typeof(IAPPriceTag))
                    {
                        priceTag = (IAPPriceTag)tagProp.GetValue(item);
                    }
                    else
                    {
                        var tagField = itemType.GetField("priceTag");
                        if (tagField != null && tagField.FieldType == typeof(IAPPriceTag))
                        {
                            priceTag = (IAPPriceTag)tagField.GetValue(item);
                        }
                    }

                    Sprite icon = (itemType.GetProperty("StoreIcon")?.GetValue(item) as Sprite) ??
                                  (itemType.GetField("iconSprite")?.GetValue(item) as Sprite);

                    bool isConsumable = true;
                    FieldInfo shopTypeField = itemType.GetField("itemType");
                    if (shopTypeField != null)
                    {
                        object val = shopTypeField.GetValue(item);
                        string strVal = val != null ? val.ToString() : "";
                        isConsumable = strVal.Contains("Single") || strVal.Equals("0");
                    }

                    string defaultPrice = itemType.GetField("defaultPriceString")?.GetValue(item) as string;
                    if (string.IsNullOrEmpty(defaultPrice)) defaultPrice = $"${priceTag.ToUsd():0.00}";

                    string title = (itemType.GetField("productName")?.GetValue(item) as string) ??
                                   (itemType.GetField("title")?.GetValue(item) as string) ?? prodId;

                    string desc = (itemType.GetField("productDescription")?.GetValue(item) as string) ??
                                  (itemType.GetField("description")?.GetValue(item) as string) ?? $"In-game {prodId}";

                    result.Add(new IAPCatalogItem
                    {
                        shelfId = shelfId,
                        productId = prodId,
                        icon = icon,
                        isConsumable = isConsumable,
                        priceTag = priceTag,
                        priceUsd = priceTag.ToUsd(),
                        defaultPriceString = defaultPrice,
                        defaultTitle = title,
                        defaultDescription = desc
                    });
                }
            }

            return result;
        }

        private static int UpdateGameDataViaReflection(ScriptableObject gameDataObj, IReadOnlyList<IAPCatalogItem> items)
        {
            if (gameDataObj == null || items == null) return 0;
            Type type = gameDataObj.GetType();

            MethodInfo getShelvesMethod = type.GetMethod("GetShopShelves", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            IEnumerable shelvesEnum = null;
            if (getShelvesMethod != null)
            {
                shelvesEnum = getShelvesMethod.Invoke(gameDataObj, null) as IEnumerable;
            }
            else
            {
                FieldInfo field = type.GetField("shopShelves", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field != null) shelvesEnum = field.GetValue(gameDataObj) as IEnumerable;
            }

            if (shelvesEnum == null) return 0;

            int updated = 0;
            foreach (var shelf in shelvesEnum)
            {
                if (shelf == null) continue;
                FieldInfo itemsField = shelf.GetType().GetField("items");
                if (itemsField == null) continue;

                var itemsArray = itemsField.GetValue(shelf) as IEnumerable;
                if (itemsArray == null) continue;

                foreach (var item in itemsArray)
                {
                    if (item == null) continue;
                    Type itemType = item.GetType();
                    string prodId = (itemType.GetProperty("ProductId")?.GetValue(item) as string) ??
                                    (itemType.GetField("productId")?.GetValue(item) as string);
                    if (string.IsNullOrEmpty(prodId)) continue;

                    for (int i = 0; i < items.Count; i++)
                    {
                        var it = items[i];
                        if (string.Equals(prodId, it.productId, StringComparison.OrdinalIgnoreCase))
                        {
                            itemType.GetField("productName")?.SetValue(item, it.defaultTitle);
                            itemType.GetField("productDescription")?.SetValue(item, it.defaultDescription);
                            if (it.icon != null) itemType.GetField("iconSprite")?.SetValue(item, it.icon);

                            var tagProp = itemType.GetProperty("PriceTag");
                            if (tagProp != null && tagProp.CanWrite) tagProp.SetValue(item, it.priceTag);
                            else itemType.GetField("priceTag")?.SetValue(item, it.priceTag);

                            itemType.GetField("costAmount")?.SetValue(item, it.priceUsd);
                            itemType.GetField("defaultPriceString")?.SetValue(item, $"$ {it.priceUsd.ToString("0.##", CultureInfo.InvariantCulture)}");
                            updated++;
                            break;
                        }
                    }
                }
            }
            return updated;
        }

        // ─────────────────────────────────────────────────────────────────────
        // Codeless Catalog Fallback
        // ─────────────────────────────────────────────────────────────────────

        private static List<IAPCatalogItem> ExtractItemsFromCodelessJson(out string foundPath)
        {
            foundPath = "";
            string[] possiblePaths = new[]
            {
                "Assets/Resources/IAPProductCatalog.json",
                "Assets/IAPProductCatalog.json"
            };

            for (int i = 0; i < possiblePaths.Length; i++)
            {
                if (File.Exists(possiblePaths[i]))
                {
                    foundPath = possiblePaths[i];
                    string json = File.ReadAllText(foundPath);
                    return ParseCodelessJson(json);
                }
            }

            var textAsset = Resources.Load<TextAsset>("IAPProductCatalog");
            if (textAsset != null)
            {
                foundPath = "Resources/IAPProductCatalog.json";
                return ParseCodelessJson(textAsset.text);
            }

            return null;
        }

        [Serializable]
        private class CodelessCatalogDto
        {
            public List<CodelessProductDto> products;
        }

        [Serializable]
        private class CodelessProductDto
        {
            public string id;
            public int type;
            public CodelessPriceDto defaultPrice;
            public List<CodelessDescDto> descriptions;
        }

        [Serializable]
        private class CodelessPriceDto
        {
            public float value;
        }

        [Serializable]
        private class CodelessDescDto
        {
            public string title;
            public string description;
        }

        private static List<IAPCatalogItem> ParseCodelessJson(string json)
        {
            var result = new List<IAPCatalogItem>();
            if (string.IsNullOrEmpty(json)) return result;

            try
            {
                var dto = JsonUtility.FromJson<CodelessCatalogDto>(json);
                if (dto?.products == null) return result;

                for (int i = 0; i < dto.products.Count; i++)
                {
                    var p = dto.products[i];
                    if (string.IsNullOrEmpty(p.id)) continue;

                    float price = p.defaultPrice != null ? p.defaultPrice.value : 0.99f;
                    string title = p.descriptions != null && p.descriptions.Count > 0 ? p.descriptions[0].title : p.id;
                    string desc = p.descriptions != null && p.descriptions.Count > 0 ? p.descriptions[0].description : p.id;

                    result.Add(new IAPCatalogItem
                    {
                        shelfId = "Codeless",
                        productId = p.id,
                        isConsumable = p.type == 0,
                        priceTag = IAPPriceTagExtensions.FromUsd(price),
                        priceUsd = price,
                        defaultPriceString = $"${price:0.00}",
                        defaultTitle = title,
                        defaultDescription = desc
                    });
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[IAPCatalogAdapter] Failed to parse codeless catalog JSON: {ex.Message}");
            }

            return result;
        }
    }
}
#endif
