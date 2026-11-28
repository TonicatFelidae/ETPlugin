#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using ET.Monetization;
using UnityEditor;
using UnityEngine;

namespace ET.Monetization.Editor
{
    /// <summary>
    /// Editor utility under ETools to export IAP product cost configurations from the catalog
    /// into "./Build" for Google Play Console and Apple App Store Connect import.
    /// Supports UnityIAPDataAsset, GameData, or Codeless IAP catalogs via IAPCatalogAdapter.
    /// </summary>
    public static class IAPCostExporter
    {
        private const string BuildFolderName = "Build";
        private const string GooglePlayCsvFileName = "GooglePlay_IAP_Products.csv";
        private const string AppleAppStoreCsvFileName = "AppleAppStore_IAP_Products.csv";
        private const string CatalogJsonFileName = "IAP_Cost_Catalog.json";
        private const string RegionalPredefinedCsvFileName = "GooglePlay_172_Regions_Predefined_Prices.csv";

        [MenuItem("ETools/Export IAP Cost", priority = 10)]
        public static void ExportIAPCost()
        {
            var items = IAPCatalogAdapter.LoadCatalogItems(out string sourceDesc);
            if (items == null || items.Count == 0)
            {
                Debug.LogWarning($"[IAPCostExporter] No IAP items found via catalog adapter ({sourceDesc}).");
                EditorUtility.DisplayDialog("Export IAP Cost", $"No IAP items found in the project.\n\nSource checked: {sourceDesc}\n\nPlease create or populate a UnityIAPDataAsset or GameData.", "OK");
                return;
            }

            string projectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? ".";
            string buildDir = Path.Combine(projectRoot, BuildFolderName);
            if (!Directory.Exists(buildDir))
            {
                Directory.CreateDirectory(buildDir);
            }

            string googlePath = Path.Combine(buildDir, GooglePlayCsvFileName);
            string applePath = Path.Combine(buildDir, AppleAppStoreCsvFileName);
            string jsonPath = Path.Combine(buildDir, CatalogJsonFileName);
            string regPath = Path.Combine(buildDir, RegionalPredefinedCsvFileName);

            File.WriteAllText(googlePath, BuildGooglePlayCsv(items), new UTF8Encoding(false));
            File.WriteAllText(applePath, BuildAppleAppStoreCsv(items), new UTF8Encoding(false));
            File.WriteAllText(jsonPath, BuildCatalogJson(items), new UTF8Encoding(false));
            File.WriteAllText(regPath, BuildRegionalPredefinedCsv(items), new UTF8Encoding(false));

            Debug.Log($"[IAPCostExporter] Exported {items.Count} IAP products (from {sourceDesc}) to:\n- {googlePath}\n- {applePath}\n- {jsonPath}\n- {regPath}");
            EditorUtility.RevealInFinder(googlePath);
        }

        private static string BuildGooglePlayCsv(List<IAPCatalogItem> entries)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Product ID,Published State,Purchase Type,Auto Translate,Locale; Title; Description,Auto Fill Prices,Price,Pricing Template ID");

            for (int i = 0; i < entries.Count; i++)
            {
                var item = entries[i];
                string productId = item.productId;
                string title = SanitizeStoreText(!string.IsNullOrEmpty(item.defaultTitle) ? item.defaultTitle : item.productId);
                string description = SanitizeStoreText(!string.IsNullOrEmpty(item.defaultDescription) ? item.defaultDescription : item.productId);
                float usdPrice = item.priceTag.ToUsd();
                long priceMicros = (long)Math.Round(usdPrice * 1_000_000f);

                string localeTitleDesc = $"en_US; {title}; {description}";
                sb.AppendLine($"{EscapeCsv(productId)},published,managed_by_android,false,{EscapeCsv(localeTitleDesc)},true,{priceMicros},");
            }

            return sb.ToString();
        }

        private static string BuildAppleAppStoreCsv(List<IAPCatalogItem> entries)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Product ID,Reference Name,Product Type,Cleared For Sale,Price USD,Display Price,Display Name (en-US),Description (en-US)");

            for (int i = 0; i < entries.Count; i++)
            {
                var item = entries[i];
                string productId = item.productId;
                string title = SanitizeStoreText(!string.IsNullOrEmpty(item.defaultTitle) ? item.defaultTitle : item.productId);
                string description = SanitizeStoreText(!string.IsNullOrEmpty(item.defaultDescription) ? item.defaultDescription : item.productId);
                string appleType = item.isConsumable ? "Consumable" : "Non-Consumable";
                float usdPrice = item.priceTag.ToUsd();
                string priceUsdStr = usdPrice.ToString("0.00", CultureInfo.InvariantCulture);
                string displayPrice = !string.IsNullOrEmpty(item.defaultPriceString) ? item.defaultPriceString : $"{usdPrice:0.##}$";

                sb.AppendLine(string.Join(",",
                    EscapeCsv(productId),
                    EscapeCsv(title),
                    EscapeCsv(appleType),
                    "TRUE",
                    EscapeCsv(priceUsdStr),
                    EscapeCsv(displayPrice),
                    EscapeCsv(title),
                    EscapeCsv(description)));
            }

            return sb.ToString();
        }

        [Serializable]
        private class ExportCatalogWrapper
        {
            public List<ExportProductEntry> products = new List<ExportProductEntry>();
        }

        [Serializable]
        private class ExportProductEntry
        {
            public string productId;
            public string shelfId;
            public string productType;
            public string appleProductType;
            public string googlePurchaseType;
            public string title;
            public string description;
            public string priceTag;
            public float priceUsd;
            public long googlePriceMicros;
            public string defaultPriceString;
        }

        private static string BuildCatalogJson(List<IAPCatalogItem> entries)
        {
            var wrapper = new ExportCatalogWrapper();
            for (int i = 0; i < entries.Count; i++)
            {
                var item = entries[i];
                float usdPrice = item.priceTag.ToUsd();
                bool isConsumable = item.isConsumable;

                wrapper.products.Add(new ExportProductEntry
                {
                    productId = item.productId,
                    shelfId = item.shelfId,
                    productType = isConsumable ? "Consumable" : "NonConsumable",
                    appleProductType = isConsumable ? "Consumable" : "Non-Consumable",
                    googlePurchaseType = "managed_by_android",
                    title = SanitizeStoreText(!string.IsNullOrEmpty(item.defaultTitle) ? item.defaultTitle : item.productId),
                    description = SanitizeStoreText(!string.IsNullOrEmpty(item.defaultDescription) ? item.defaultDescription : item.productId),
                    priceTag = item.priceTag.ToTagName(),
                    priceUsd = usdPrice,
                    googlePriceMicros = (long)Math.Round(usdPrice * 1_000_000f),
                    defaultPriceString = !string.IsNullOrEmpty(item.defaultPriceString) ? item.defaultPriceString : $"{usdPrice:0.##}$"
                });
            }

            return JsonUtility.ToJson(wrapper, true);
        }

        private static string BuildRegionalPredefinedCsv(List<IAPCatalogItem> entries)
        {
            var sb = new StringBuilder();
            var allRegions = IAPRegionalPricingDatabase.GetAllEntries();

            sb.Append("Product ID,Shelf ID,Price Tag,Base USD");
            for (int r = 0; r < allRegions.Count; r++)
            {
                sb.Append($",{EscapeCsv(allRegions[r].countryName + " (" + allRegions[r].currency + ")")}");
            }
            sb.AppendLine();

            for (int i = 0; i < entries.Count; i++)
            {
                var item = entries[i];
                var tag = item.priceTag;
                sb.Append($"{EscapeCsv(item.productId)},{EscapeCsv(item.shelfId)},{EscapeCsv(tag.ToTagName())},{tag.ToUsd().ToString("0.00", CultureInfo.InvariantCulture)}");
                for (int r = 0; r < allRegions.Count; r++)
                {
                    sb.Append($",{EscapeCsv(allRegions[r].GetFormattedPrice(tag))}");
                }
                sb.AppendLine();
            }

            return sb.ToString();
        }

        private static string SanitizeStoreText(string input)
        {
            if (string.IsNullOrEmpty(input)) return "";
            string clean = Regex.Replace(input, @"<[^>]*>", "");
            clean = clean.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ").Trim();
            clean = Regex.Replace(clean, @"\s+", " ");
            return clean;
        }

        private static string EscapeCsv(string field)
        {
            if (field == null) return "\"\"";
            bool containsSpecial = field.IndexOfAny(new[] { ',', '"', '\n', '\r' }) != -1;
            if (containsSpecial)
            {
                return $"\"{field.Replace("\"", "\"\"")}\"";
            }
            return field;
        }
    }
}
#endif
