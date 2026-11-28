#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using ET.Monetization;
using UnityEditor;
using UnityEngine;

namespace ET.Monetization.Editor
{
    /// <summary>
    /// Editor window under ETools/Review Regional Pricing (CSV).
    /// Allows inspecting, searching, and validating predefined regional prices across 172 regions
    /// before publishing to Google Play (androidpublisher v3 onetimeproducts).
    /// Note: Apple App Store uses an automated Base Territory global tier matrix instead of custom per-region prices.
    /// Reference: Google_Play_172_Regions_Tax_Reference_2026_Full_Prices.csv
    /// </summary>
    public class IAPRegionalPriceReviewWindow : EditorWindow
    {
        private string _targetProductId = "";
        private IAPPriceTag _selectedTag = IAPPriceTag.tag_1_99;
        private string _searchFilter = "";
        private Vector2 _scrollPos;
        private int _filterMode = 0; // 0 = All, 1 = Reduced (<100%), 2 = Full (100%), 3 = Google Collects, 4 = Dev Responsible

        private static readonly string[] FilterModeOptions = new[]
        {
            "All Regions (173)",
            "Reduced Purchasing Power (<100%)",
            "Full 100% Price Tier",
            "Google Collects & Remits",
            "Developer Responsible"
        };

        [MenuItem("ETools/Review Regional Pricing (CSV)")]
        public static void ShowWindow()
        {
            Open("", IAPPriceTag.tag_1_99);
        }

        public static void Open(string productId, IAPPriceTag initialTag)
        {
            var win = GetWindow<IAPRegionalPriceReviewWindow>("Regional Pricing");
            win.minSize = new Vector2(920, 520);
            win._targetProductId = productId ?? "";
            win._selectedTag = initialTag;
            win.Show();
        }

        private void OnEnable()
        {
            // Ensure pricing database is loaded
            IAPRegionalPricingDatabase.GetAllEntries();
        }

        private void OnGUI()
        {
            DrawHeader();
            EditorGUILayout.Space(6);
            DrawQuickHighlights();
            EditorGUILayout.Space(6);
            DrawFilterToolbar();
            EditorGUILayout.Space(4);
            DrawRegionsTable();
            EditorGUILayout.Space(4);
            DrawFooter();
        }

        private void DrawHeader()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("🌍 Google Play 172-Region Pricing Matrix (2026 Reference)", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();

            if (GUILayout.Button("Reload CSV", EditorStyles.miniButton, GUILayout.Width(90)))
            {
                IAPRegionalPricingDatabase.Reload();
                ShowNotification(new GUIContent("CSV Reloaded!"));
            }

            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(4);

            EditorGUILayout.BeginHorizontal();

            if (!string.IsNullOrEmpty(_targetProductId))
            {
                GUILayout.Label($"Target Product: <b>{_targetProductId}</b>", GetRichLabelStyle(), GUILayout.Width(220));
            }

            GUILayout.Label("Select Price Tag:", GUILayout.Width(110));
            EditorGUI.BeginChangeCheck();
            int curTag = (int)_selectedTag;
            int newTag = EditorGUILayout.Popup(curTag, IAPPriceTagExtensions.DisplayLabels, GUILayout.Width(180));
            if (EditorGUI.EndChangeCheck())
            {
                _selectedTag = (IAPPriceTag)newTag;
            }

            GUILayout.Label($"Base USD: <b>${_selectedTag.ToUsd():F2}</b>", GetRichLabelStyle(), GUILayout.Width(110));
            GUILayout.FlexibleSpace();

            GUILayout.Label($"Source: {IAPRegionalPricingDatabase.LoadedSource}", EditorStyles.miniLabel);

            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        private void DrawQuickHighlights()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);

            DrawHighlightChip("🇻🇳 Vietnam", IAPRegionalPricingDatabase.GetFormattedPrice("VN", _selectedTag), "45% (Google 5% VAT+5% CIT)", new Color(0.15f, 0.45f, 0.2f, 0.25f));
            DrawHighlightChip("🇺🇸 United States", IAPRegionalPricingDatabase.GetFormattedPrice("US", _selectedTag), "100% Base (Sales tax extra)", new Color(0.2f, 0.3f, 0.5f, 0.2f));
            DrawHighlightChip("🇪🇺 Germany (EU)", IAPRegionalPricingDatabase.GetFormattedPrice("DE", _selectedTag), "100% (19% VAT inclusive)", new Color(0.3f, 0.3f, 0.3f, 0.2f));
            DrawHighlightChip("🇬🇧 United Kingdom", IAPRegionalPricingDatabase.GetFormattedPrice("GB", _selectedTag), "100% (20% VAT inclusive)", new Color(0.3f, 0.3f, 0.3f, 0.2f));
            DrawHighlightChip("🇯🇵 Japan", IAPRegionalPricingDatabase.GetFormattedPrice("JP", _selectedTag), "100% (10% JCT inclusive)", new Color(0.3f, 0.3f, 0.3f, 0.2f));

            EditorGUILayout.EndHorizontal();
        }

        private void DrawHighlightChip(string label, string price, string note, Color bgColor)
        {
            Color oldBg = GUI.backgroundColor;
            GUI.backgroundColor = bgColor;
            EditorGUILayout.BeginVertical(EditorStyles.textArea, GUILayout.ExpandWidth(true));
            GUI.backgroundColor = oldBg;

            GUILayout.Label(label, EditorStyles.boldLabel);
            GUILayout.Label($"<b>{price}</b>", GetRichLabelStyle());
            GUILayout.Label(note, EditorStyles.miniLabel);

            EditorGUILayout.EndVertical();
        }

        private void DrawFilterToolbar()
        {
            EditorGUILayout.BeginHorizontal();

            GUILayout.Label("Search:", GUILayout.Width(50));
            _searchFilter = EditorGUILayout.TextField(_searchFilter, EditorStyles.toolbarSearchField, GUILayout.Width(240));
            if (!string.IsNullOrEmpty(_searchFilter) && GUILayout.Button("×", EditorStyles.miniButton, GUILayout.Width(20)))
            {
                _searchFilter = "";
                GUI.FocusControl(null);
            }

            GUILayout.Space(12);
            GUILayout.Label("Filter:", GUILayout.Width(40));
            _filterMode = EditorGUILayout.Popup(_filterMode, FilterModeOptions, GUILayout.Width(230));

            GUILayout.FlexibleSpace();

            EditorGUILayout.EndHorizontal();
        }

        private void DrawRegionsTable()
        {
            var entries = IAPRegionalPricingDatabase.GetAllEntries();

            // Table header
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            GUILayout.Label("Code", EditorStyles.boldLabel, GUILayout.Width(45));
            GUILayout.Label("Country / Territory", EditorStyles.boldLabel, GUILayout.Width(150));
            GUILayout.Label("Currency", EditorStyles.boldLabel, GUILayout.Width(65));
            GUILayout.Label($"Predefined Price ({_selectedTag.ToTagName()})", EditorStyles.boldLabel, GUILayout.Width(140));
            GUILayout.Label("Tax Rate", EditorStyles.boldLabel, GUILayout.Width(65));
            GUILayout.Label("Display", EditorStyles.boldLabel, GUILayout.Width(75));
            GUILayout.Label("Est %", EditorStyles.boldLabel, GUILayout.Width(50));
            GUILayout.Label("Collection Responsibility & Notes", EditorStyles.boldLabel, GUILayout.MinWidth(220));
            EditorGUILayout.EndHorizontal();

            _scrollPos = EditorGUILayout.BeginScrollView(_scrollPos, GUILayout.ExpandHeight(true));

            int displayedCount = 0;
            string filterLower = (_searchFilter ?? "").Trim().ToLowerInvariant();

            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (!PassesFilter(entry, filterLower)) continue;

                displayedCount++;

                // Alternating row background
                Rect rowRect = EditorGUILayout.BeginHorizontal(displayedCount % 2 == 0 ? EditorStyles.helpBox : EditorStyles.label);

                // Highlight Vietnam / key strategic regions
                bool isStrategic = entry.regionCode == "VN" || entry.regionCode == "US" || entry.regionCode == "JP" || entry.regionCode == "BR";
                if (isStrategic)
                {
                    EditorGUI.DrawRect(new Rect(rowRect.x, rowRect.y, 3, rowRect.height), new Color(0.2f, 0.8f, 0.4f, 0.8f));
                }

                GUILayout.Label($"<b>{entry.regionCode}</b>", GetRichLabelStyle(), GUILayout.Width(45));
                GUILayout.Label(entry.countryName, EditorStyles.label, GUILayout.Width(150));
                GUILayout.Label(entry.currency, EditorStyles.miniLabel, GUILayout.Width(65));

                // Price display with formatted price
                string formattedPrice = entry.GetFormattedPrice(_selectedTag);
                GUILayout.Label($"<b>{formattedPrice}</b>", GetRichLabelStyle(), GUILayout.Width(140));

                GUILayout.Label(entry.taxRateType, EditorStyles.miniLabel, GUILayout.Width(65));
                GUILayout.Label(entry.priceDisplayType, EditorStyles.miniLabel, GUILayout.Width(75));

                // Color code percentage
                string pct = entry.estimatePricePercentage;
                Color pctColor = pct.Contains("100%") ? Color.white : new Color(0.4f, 0.9f, 0.5f);
                Color oldColor = GUI.contentColor;
                GUI.contentColor = pctColor;
                GUILayout.Label(pct, EditorStyles.miniLabel, GUILayout.Width(50));
                GUI.contentColor = oldColor;

                // Notes & Responsibility
                string notes = entry.collectionResponsibility;
                if (!string.IsNullOrEmpty(entry.withholdingTaxNotes) && entry.withholdingTaxNotes != "0%")
                {
                    notes += $" | {entry.withholdingTaxNotes}";
                }
                GUILayout.Label(notes, EditorStyles.miniLabel, GUILayout.MinWidth(220));

                EditorGUILayout.EndHorizontal();
            }

            if (displayedCount == 0)
            {
                EditorGUILayout.HelpBox("No regions match the current search or filter criteria.", MessageType.Info);
            }

            EditorGUILayout.EndScrollView();
        }

        private bool PassesFilter(IAPRegionalPriceEntry entry, string filter)
        {
            if (entry == null) return false;

            if (!string.IsNullOrEmpty(filter))
            {
                bool match = entry.regionCode.ToLowerInvariant().Contains(filter) ||
                             entry.countryName.ToLowerInvariant().Contains(filter) ||
                             entry.currency.ToLowerInvariant().Contains(filter) ||
                             entry.GetFormattedPrice(_selectedTag).ToLowerInvariant().Contains(filter);
                if (!match) return false;
            }

            switch (_filterMode)
            {
                case 1: // Reduced (<100%)
                    return !entry.estimatePricePercentage.Contains("100%");
                case 2: // 100%
                    return entry.estimatePricePercentage.Contains("100%");
                case 3: // Google collects
                    return entry.collectionResponsibility.ToLowerInvariant().Contains("google");
                case 4: // Developer responsible
                    return entry.collectionResponsibility.ToLowerInvariant().Contains("developer");
                default:
                    return true;
            }
        }

        private void DrawFooter()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
            GUILayout.Label("💡 <b>Google Play</b>: Custom pricing per region (e.g. tag_1.99 = 22,000 VND in VN). <b>Apple App Store</b>: Uses USA base territory with automated global matrix.", GetRichLabelStyle());
            GUILayout.FlexibleSpace();
            GUILayout.Label($"Total Regions: {IAPRegionalPricingDatabase.GetAllEntries().Count}", EditorStyles.miniLabel);
            EditorGUILayout.EndHorizontal();
        }

        private static GUIStyle _richLabelStyle;
        private static GUIStyle GetRichLabelStyle()
        {
            if (_richLabelStyle == null)
            {
                _richLabelStyle = new GUIStyle(EditorStyles.label)
                {
                    richText = true
                };
            }
            return _richLabelStyle;
        }
    }
}
#endif
