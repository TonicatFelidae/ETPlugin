using ET.SupportKit.Collection;
using System;
using System.Collections.Generic;
using UnityEngine;
using ET.FileSystem;
using UnityEngine.Events;
using System.Linq;
using ET.FileSystem.FileReader;
using ETEngine.SignalSystem;
using VContainer;

namespace ET.Module.Dialogue
{
    /// <summary>
    /// Unified CSV-driven conversation manager powered by ETEngine's ISignalBus.
    /// Supports linear talks, multi-contact phone chats, calls, multi-column localization,
    /// per-NPC/contact channel tracking, categorized event dispatch, and 100% CSV-controlled choices.
    /// </summary>
    public class DialogueManager : MonoBehaviour
    {
        public const string DEFAULT_CHANNEL = "default";

        #region Data
        public Dictionary<string, Conversation> data;

        [Header("DATA EXTRACT")]
        public bool readAllDataOnAwake;
        public string loadingProtocolID = "DialogueManagerProtocol";
        public string dataFileID = "Dia";
        public int readFromIndex = 0;
        public int readToIndex = 100;

        [Header("LANGUAGE")]
        [Tooltip("Optional CSV header name (e.g., English, Vietnamese, Japanese). Overrides languageColumnIndex when matched.")]
        public string languageHeaderName = "English";
        [Tooltip("Fallback CSV column index (3 = English, 4 = Vietnamese, 5+ = other languages).")]
        public int languageColumnIndex = 3;

        [Header("EVENT REGISTRY (Editable — No Hardcoding)")]
        public DialogueEventRegistry eventRegistry = new DialogueEventRegistry();

        [Header("CLASS REFERENCES")]
        [SerializeField] private FileReaderManager _fileReaderManager;
        #endregion

        private ISignalBus _signalBus;
        private readonly Dictionary<string, ChannelState> _channels = new Dictionary<string, ChannelState>();
        private readonly Dictionary<string, UnityAction> _channelFinishCallbacks = new Dictionary<string, UnityAction>();

        public ISignalBus SignalBus => _signalBus;
        public bool isPlaying => GetChannelState(DEFAULT_CHANNEL).isPlaying;
        public bool isWaitingForChoice => GetChannelState(DEFAULT_CHANNEL).isWaitingForChoice;

        [Header("EVENTS (Default / Global)")]
        public UnityEvent<Conversation> onConversationChange = new();
        public UnityEvent<Dialogue> onConversationPlay = new();
        public UnityEvent<List<DialogueChoice>> onChoicesShow = new();
        public UnityEvent<string> onDialogueEvent = new();
        public UnityEvent<Conversation> onConversationFinish = new();

        [Header("EVENTS (Per-Channel / Contact / NPC)")]
        public UnityEvent<string, Conversation> onChannelConversationChange = new();
        public UnityEvent<string, Dialogue> onChannelConversationPlay = new();
        public UnityEvent<string, List<DialogueChoice>> onChannelChoicesShow = new();
        public UnityEvent<string, string> onChannelDialogueEvent = new();
        public UnityEvent<string, Conversation> onChannelConversationFinish = new();

        [Inject]
        public void Construct(ISignalBus signalBus)
        {
            _signalBus = signalBus;
        }

        public void SetSignalBus(ISignalBus signalBus)
        {
            _signalBus = signalBus;
        }

        [ContextMenu("Load Default Types & Events")]
        public void LoadDefaultTypesAndEvents()
        {
            eventRegistry.LoadDefaults();
        }

        private void Awake()
        {
            ApplyLanguageExtractorSettings();
            _fileReaderManager.AddDataLoadingProtocol(
                new DataLoadingProtocol(
                    loadingProtocolID,
                    dataFileID,
                    DataPathLocation.StreamingAssetsData,
                    FolderPath.DialogueData,
                    FileReaderID.Csv_TextLines_Comma,
                    DataExtractorFunc_Dialogue.KeyConversation
                )
            );
            if (readAllDataOnAwake)
            {
                ReadAllData();
            }
        }

        private void ApplyLanguageExtractorSettings()
        {
            DataExtractorFunc_Dialogue.languageHeaderName = languageHeaderName;
            DataExtractorFunc_Dialogue.languageColumnIndex = languageColumnIndex;
        }

        public void ReadAllData()
        {
            ApplyLanguageExtractorSettings();
            data = new Dictionary<string, Conversation>();
            SetData(_fileReaderManager.GetData(loadingProtocolID, readFromIndex, readToIndex));
        }

        public void RegisterLanguageColumn(string languageName, int columnIndex)
        {
            DataExtractorFunc_Dialogue.RegisterLanguageColumn(languageName, columnIndex);
        }

        public void SetLanguage(string languageName)
        {
            languageHeaderName = languageName;
            if (DataExtractorFunc_Dialogue.TryResolveLanguageColumn(languageName, out int col))
            {
                languageColumnIndex = col;
            }
            ReadAllData();
        }

        public void SetLanguageColumn(int columnIndex)
        {
            languageHeaderName = string.Empty;
            languageColumnIndex = columnIndex;
            ReadAllData();
        }

        #region Channel Tracking & Persistence
        public ChannelState GetChannelState(string channelId)
        {
            if (!_channels.TryGetValue(channelId, out ChannelState state))
            {
                state = new ChannelState(channelId);
                _channels[channelId] = state;
            }
            return state;
        }

        public bool HasCompleted(string channelId, string conversationId)
        {
            return GetChannelState(channelId).completedConversationIds.Contains(conversationId);
        }

        public void ResetChannel(string channelId)
        {
            _channels[channelId] = new ChannelState(channelId);
            _channelFinishCallbacks.Remove(channelId);
        }

        public DialogueSaveSnapshot CaptureSnapshot()
        {
            DialogueSaveSnapshot snapshot = new DialogueSaveSnapshot();
            foreach (ChannelState state in _channels.Values)
            {
                snapshot.channels.Add(new ChannelState(state.channelId)
                {
                    currentConversationId = state.currentConversationId,
                    currentLineIndex = state.currentLineIndex,
                    isPlaying = state.isPlaying,
                    isWaitingForChoice = state.isWaitingForChoice,
                    completedConversationIds = new List<string>(state.completedConversationIds)
                });
            }
            return snapshot;
        }

        public void RestoreSnapshot(DialogueSaveSnapshot snapshot)
        {
            _channels.Clear();
            _channelFinishCallbacks.Clear();
            foreach (ChannelState saved in snapshot.channels)
            {
                _channels[saved.channelId] = new ChannelState(saved.channelId)
                {
                    currentConversationId = saved.currentConversationId,
                    currentLineIndex = saved.currentLineIndex,
                    isPlaying = saved.isPlaying,
                    isWaitingForChoice = saved.isWaitingForChoice,
                    completedConversationIds = new List<string>(saved.completedConversationIds)
                };
            }
        }
        #endregion

        #region Play Entry (Default Channel — Backward Compatible)
        public void SetRandomIndexAndPlay(string index, UnityAction onStart = null, UnityAction onFinish = null)
        {
            SetRandomIndexAndPlay(DEFAULT_CHANNEL, index, onStart, onFinish);
        }

        public void SetIndexAndPlay(string index, UnityAction onStart = null, UnityAction onFinish = null)
        {
            SetIndexAndPlay(DEFAULT_CHANNEL, index, onStart, onFinish);
        }

        public void Play()
        {
            Play(DEFAULT_CHANNEL);
        }

        public void SelectChoice(int choiceIndex)
        {
            SelectChoice(DEFAULT_CHANNEL, choiceIndex);
        }
        #endregion

        #region Play Entry (Per-Channel: NPC / Phone Contact)
        public void SetRandomIndexAndPlay(string channelId, string index, UnityAction onStart = null, UnityAction onFinish = null)
        {
            SetIndexAndPlay(channelId, GetRandomIDFromAlternativeGroup(index), onStart, onFinish);
        }

        public void SetIndexAndPlay(string channelId, string index, UnityAction onStart = null, UnityAction onFinish = null)
        {
            Conversation conversation = data[index];
            ChannelState state = GetChannelState(channelId);

            state.currentConversationId = index;
            state.currentLineIndex = 0;
            state.isPlaying = true;
            state.isWaitingForChoice = false;
            _channelFinishCallbacks[channelId] = onFinish;

            onConversationChange.Invoke(conversation);
            onChannelConversationChange.Invoke(channelId, conversation);

            _signalBus.Fire(new DialogueTypeSignal(channelId, conversation));
            if (!string.IsNullOrEmpty(conversation.conversationType))
            {
                _signalBus.Fire(new DialogueSignal(channelId, conversation.ID, string.Empty, DialogueEventCategory.ConversationType, conversation.conversationType));
            }

            conversation.onStart?.Invoke();
            onStart?.Invoke();

            Play(channelId);
        }

        /// <summary>
        /// Advances the given channel by one line, or presents CSV choices when lines end.
        /// </summary>
        public void Play(string channelId)
        {
            ChannelState state = GetChannelState(channelId);
            if (string.IsNullOrEmpty(state.currentConversationId) || state.isWaitingForChoice)
            {
                return;
            }

            Conversation current = data[state.currentConversationId];
            if (state.currentLineIndex < current.dialogues.Count)
            {
                Dialogue line = current.dialogues[state.currentLineIndex];
                state.currentLineIndex += 1;

                onConversationPlay.Invoke(line);
                onChannelConversationPlay.Invoke(channelId, line);

                _signalBus.Fire(new DialogueActionSignal(channelId, current.ID, line));
                if (!string.IsNullOrEmpty(line.actionCode))
                {
                    _signalBus.Fire(new DialogueSignal(channelId, current.ID, line.ID, DialogueEventCategory.Action, line.actionCode, line));
                }
            }
            else if (current.choices.Count > 0)
            {
                state.isWaitingForChoice = true;
                onChoicesShow.Invoke(current.choices);
                onChannelChoicesShow.Invoke(channelId, current.choices);
                _signalBus.Fire(new DialogueChoicesSignal(channelId, current.ID, current.choices));
            }
            else
            {
                ConversationFinished(channelId);
            }
        }

        /// <summary>
        /// Selects a CSV-defined choice on the given channel, pushes its categorized signal (if any), and branches to nextConversationId.
        /// </summary>
        public void SelectChoice(string channelId, int choiceIndex)
        {
            ChannelState state = GetChannelState(channelId);
            if (!state.isWaitingForChoice || string.IsNullOrEmpty(state.currentConversationId))
            {
                return;
            }

            Conversation current = data[state.currentConversationId];
            DialogueChoice chosen = current.choices[choiceIndex];
            state.isWaitingForChoice = false;

            if (!string.IsNullOrEmpty(chosen.eventId))
            {
                DispatchEventKey(channelId, current.ID, chosen.eventId);
                if (!state.isPlaying) return; // e.g., if a command ended the conversation
            }

            if (string.IsNullOrEmpty(chosen.nextConversationId) ||
                string.Equals(chosen.nextConversationId, "END", StringComparison.OrdinalIgnoreCase))
            {
                ConversationFinished(channelId);
            }
            else
            {
                _channelFinishCallbacks.TryGetValue(channelId, out UnityAction preservedFinish);
                SetIndexAndPlay(channelId, chosen.nextConversationId, null, preservedFinish);
            }
        }

        /// <summary>
        /// Allows any NPC, Phone UI, or SignalBus listener to cleanly terminate an active conversation on a channel.
        /// </summary>
        public void ForceEndConversation(string channelId = DEFAULT_CHANNEL)
        {
            ChannelState state = GetChannelState(channelId);
            if (!state.isPlaying || string.IsNullOrEmpty(state.currentConversationId))
            {
                return;
            }
            ConversationFinished(channelId, suppressNextChain: true);
        }

        private void DispatchEventKey(string channelId, string conversationId, string eventKey)
        {
            DialogueEventCategory category = eventRegistry.ResolveEventCategory(eventKey);

            onDialogueEvent.Invoke(eventKey);
            onChannelDialogueEvent.Invoke(channelId, eventKey);

            _signalBus.Fire(new DialogueSignal(channelId, conversationId, string.Empty, category, eventKey));

            switch (category)
            {
                case DialogueEventCategory.Command:
                    _signalBus.Fire(new DialogueCommandSignal(channelId, conversationId, eventKey));
                    if (string.Equals(eventKey, "end_conversation", StringComparison.OrdinalIgnoreCase))
                    {
                        ForceEndConversation(channelId);
                    }
                    break;
                case DialogueEventCategory.Action:
                    _signalBus.Fire(new DialogueActionSignal(channelId, conversationId, new Dialogue(string.Empty, eventKey, string.Empty)));
                    break;
                default:
                    _signalBus.Fire(new DialogueEventSignal(channelId, conversationId, eventKey));
                    break;
            }
        }

        private void ConversationFinished(string channelId, bool suppressNextChain = false)
        {
            ChannelState state = GetChannelState(channelId);
            Conversation previousConversation = data[state.currentConversationId];

            if (!state.completedConversationIds.Contains(previousConversation.ID))
            {
                state.completedConversationIds.Add(previousConversation.ID);
            }

            _channelFinishCallbacks.TryGetValue(channelId, out UnityAction finishCallback);
            _channelFinishCallbacks.Remove(channelId);

            if (!suppressNextChain && !string.IsNullOrEmpty(previousConversation.finishEventId))
            {
                DispatchEventKey(channelId, previousConversation.ID, previousConversation.finishEventId);
            }

            onConversationFinish.Invoke(previousConversation);
            onChannelConversationFinish.Invoke(channelId, previousConversation);
            _signalBus.Fire(new DialogueFinishedSignal(channelId, previousConversation));

            state.currentLineIndex = 0;
            state.currentConversationId = null;
            state.isPlaying = false;
            state.isWaitingForChoice = false;

            previousConversation.onFinish?.Invoke();
            finishCallback?.Invoke();

            if (!suppressNextChain &&
                !string.IsNullOrEmpty(previousConversation.nextConversationId) &&
                !string.Equals(previousConversation.nextConversationId, "END", StringComparison.OrdinalIgnoreCase))
            {
                SetIndexAndPlay(channelId, previousConversation.nextConversationId);
            }
        }
        #endregion

        private string GetRandomIDFromAlternativeGroup(string inputIndex)
        {
            List<string> listKeys = data.Where(kv => kv.Key.Contains(inputIndex)).Select(kv => kv.Key).ToList();
            return listKeys.RandomElement();
        }

        #region Data
        public void SetData(List<Dictionary<string, object>> rawListDataFromFileManager)
        {
            if (data == null) data = new Dictionary<string, Conversation>();
            foreach (var item in rawListDataFromFileManager)
            {
                data = data.Merge(item.ToDictionary_Dynamic(DataExtractorConverterFunc_Dialogue.objConversation));
            }
            D.Sys.File($"Dialogue Data: {data.Count}");
        }

        public Conversation GetConversation(string index)
        {
            return data[index];
        }
        #endregion
    }
}
