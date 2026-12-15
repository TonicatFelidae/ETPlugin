using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using ET.FileSystem;
using ET.FileSystem.FileReader;
using ET.SupportKit.Collection;

namespace ET.Module.Dialogue
{
    public static class DataExtractorFunc_Dialogue
    {
        // Column 0: ID | Column 1: Type | Column 2: Description/note | Column 3+: Language columns (3 = English, 4 = Vietnamese, ...)
        public static int languageColumnIndex = 3;
        public static string languageHeaderName = string.Empty;
        public static readonly Dictionary<string, int> languageColumns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            { "English", 3 },
            { "EN", 3 },
            { "Vietnamese", 4 },
            { "VI", 4 }
        };

        private static readonly Regex CHOICE_REGEX = new Regex(@"^Choice\[([^\]|]+)(?:\|([^\]]+))?\]:\s*(.+)$", RegexOptions.Compiled);
        private static readonly Regex NEXT_REGEX = new Regex(@"^Next\[([^\]]+)\]$", RegexOptions.Compiled);
        private static readonly Regex EVENT_REGEX = new Regex(@"^Event\[([^\]]+)\]$", RegexOptions.Compiled);
        private static readonly Regex SPEAKER_ACTION_REGEX = new Regex(@"^(\w+)\[([^\]]+)\]:\s*(.*)$", RegexOptions.Compiled);
        private static readonly Regex SPEAKER_SIMPLE_REGEX = new Regex(@"^([A-Za-z_]\w*):\s+(.+)$", RegexOptions.Compiled);

        public static void RegisterLanguageColumn(string languageName, int columnIndex)
        {
            languageColumns[languageName] = columnIndex;
        }

        public static bool TryResolveLanguageColumn(string languageName, out int columnIndex)
        {
            return languageColumns.TryGetValue(languageName, out columnIndex);
        }

        public static DictionaryItem KeyConversation(int i, List<string> list_column)
        {
            DictionaryItem dictionaryItem = new DictionaryItem();
            string id = list_column[0].Trim();

            // Auto-capture language headers if row 0 is the CSV header row
            if (i == 0 && string.Equals(id, "ID", StringComparison.OrdinalIgnoreCase))
            {
                for (int col = 3; col < list_column.Count; col++)
                {
                    string header = list_column[col].Trim();
                    if (!string.IsNullOrEmpty(header))
                    {
                        languageColumns[header] = col;
                    }
                }
            }

            string convType = list_column.Count > 1 ? list_column[1].Trim() : string.Empty;

            int contentCol = languageColumnIndex;
            if (!string.IsNullOrEmpty(languageHeaderName) &&
                languageColumns.TryGetValue(languageHeaderName, out int namedCol))
            {
                contentCol = namedCol;
            }

            if (contentCol >= list_column.Count || string.IsNullOrEmpty(list_column[contentCol]))
            {
                contentCol = 3; // fallback to default English column
            }

            string rawContent = contentCol < list_column.Count ? list_column[contentCol] : string.Empty;
            string[] rawLines = rawContent.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

            Conversation conversationData = new Conversation
            {
                ID = id,
                conversationType = convType,
                speakerType = ParseSpeakerType(convType)
            };

            for (int j = 0; j < rawLines.Length; j++)
            {
                string line = rawLines[j].Trim();
                if (string.IsNullOrEmpty(line)) continue;

                Match choiceMatch = CHOICE_REGEX.Match(line);
                if (choiceMatch.Success)
                {
                    string nextId = choiceMatch.Groups[1].Value.Trim();
                    string eventId = choiceMatch.Groups[2].Success ? choiceMatch.Groups[2].Value.Trim() : string.Empty;
                    string choiceText = choiceMatch.Groups[3].Value.Trim();
                    conversationData.choices.Add(new DialogueChoice(choiceText, nextId, eventId));
                    continue;
                }

                Match nextMatch = NEXT_REGEX.Match(line);
                if (nextMatch.Success)
                {
                    conversationData.nextConversationId = nextMatch.Groups[1].Value.Trim();
                    continue;
                }

                Match eventMatch = EVENT_REGEX.Match(line);
                if (eventMatch.Success)
                {
                    conversationData.finishEventId = eventMatch.Groups[1].Value.Trim();
                    continue;
                }

                conversationData.dialogues.Add(ReadDialogue(line));
            }

            dictionaryItem.key = id;
            dictionaryItem.value = conversationData;
            return dictionaryItem;
        }

        private static SpeakerType ParseSpeakerType(string convType)
        {
            if (string.Equals(convType, "nara", StringComparison.OrdinalIgnoreCase))
            {
                return SpeakerType.NaraBox;
            }
            if (!string.IsNullOrEmpty(convType))
            {
                return SpeakerType.SingleConverstion;
            }
            return SpeakerType.Default;
        }

        private static Dialogue ReadDialogue(string input)
        {
            Match actionMatch = SPEAKER_ACTION_REGEX.Match(input);
            if (actionMatch.Success)
            {
                return new Dialogue(
                    actionMatch.Groups[1].Value.Trim(),
                    actionMatch.Groups[2].Value.Trim(),
                    actionMatch.Groups[3].Value.Trim()
                );
            }

            Match simpleMatch = SPEAKER_SIMPLE_REGEX.Match(input);
            if (simpleMatch.Success)
            {
                return new Dialogue(
                    simpleMatch.Groups[1].Value.Trim(),
                    "nor",
                    simpleMatch.Groups[2].Value.Trim()
                );
            }

            return new Dialogue(string.Empty, string.Empty, input);
        }
    }

    public static class DataExtractorConverterFunc_Dialogue
    {
        public static Func<object, Conversation> objConversation = data => (Conversation)data;
    }
}
