using System;
using System.Collections.Generic;

namespace ET.Module.Dialogue
{
    public enum DialogueEventCategory
    {
        ConversationType,
        Action,
        GameplayEvent,
        Command
    }

    [Serializable]
    public class DialogueEventRegistry
    {
        public List<string> conversationTypes = new List<string>();
        public List<string> actionTags = new List<string>();
        public List<string> gameplayEvents = new List<string>();
        public List<string> commands = new List<string>();

        public void LoadDefaults()
        {
            conversationTypes = new List<string>
            {
                "talk",
                "chat",
                "call",
                "nara"
            };

            actionTags = new List<string>
            {
                "nor",
                "whisper",
                "angry",
                "sad",
                "happy",
                "warm",
                "suspicious",
                "glitch",
                "care",
                "scream",
                "mirror",
                "photo"
            };

            gameplayEvents = new List<string>
            {
                "unlock_phone",
                "trigger_blackout",
                "sacrifice_accept",
                "sacrifice_refuse",
                "show_reality_glimpse"
            };

            commands = new List<string>
            {
                "end_conversation",
                "pause_dialogue",
                "close_phone"
            };
        }

        public DialogueEventCategory ResolveEventCategory(string key)
        {
            if (ContainsIgnoreCase(commands, key)) return DialogueEventCategory.Command;
            if (ContainsIgnoreCase(actionTags, key)) return DialogueEventCategory.Action;
            if (ContainsIgnoreCase(conversationTypes, key)) return DialogueEventCategory.ConversationType;
            return DialogueEventCategory.GameplayEvent;
        }

        private static bool ContainsIgnoreCase(List<string> list, string key)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], key, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Universal categorized signal fired through ETEngine's ISignalBus for any dialogue tag, type, command, or event.
    /// </summary>
    public readonly struct DialogueSignal
    {
        public readonly string channelId;
        public readonly string conversationId;
        public readonly string speaker;
        public readonly DialogueEventCategory category;
        public readonly string key;
        public readonly Dialogue line;

        public DialogueSignal(string channelId, string conversationId, string speaker, DialogueEventCategory category, string key, Dialogue line = default)
        {
            this.channelId = channelId;
            this.conversationId = conversationId;
            this.speaker = speaker;
            this.category = category;
            this.key = key;
            this.line = line;
        }
    }

    public readonly struct DialogueTypeSignal
    {
        public readonly string channelId;
        public readonly Conversation conversation;
        public readonly string conversationType;

        public DialogueTypeSignal(string channelId, Conversation conversation)
        {
            this.channelId = channelId;
            this.conversation = conversation;
            this.conversationType = conversation.conversationType;
        }
    }

    public readonly struct DialogueActionSignal
    {
        public readonly string channelId;
        public readonly string conversationId;
        public readonly string speaker;
        public readonly string actionCode;
        public readonly Dialogue line;

        public DialogueActionSignal(string channelId, string conversationId, Dialogue line)
        {
            this.channelId = channelId;
            this.conversationId = conversationId;
            this.speaker = line.ID;
            this.actionCode = line.actionCode;
            this.line = line;
        }
    }

    public readonly struct DialogueEventSignal
    {
        public readonly string channelId;
        public readonly string conversationId;
        public readonly string eventId;

        public DialogueEventSignal(string channelId, string conversationId, string eventId)
        {
            this.channelId = channelId;
            this.conversationId = conversationId;
            this.eventId = eventId;
        }
    }

    public readonly struct DialogueCommandSignal
    {
        public readonly string channelId;
        public readonly string conversationId;
        public readonly string commandId;

        public DialogueCommandSignal(string channelId, string conversationId, string commandId)
        {
            this.channelId = channelId;
            this.conversationId = conversationId;
            this.commandId = commandId;
        }
    }

    public readonly struct DialogueChoicesSignal
    {
        public readonly string channelId;
        public readonly string conversationId;
        public readonly List<DialogueChoice> choices;

        public DialogueChoicesSignal(string channelId, string conversationId, List<DialogueChoice> choices)
        {
            this.channelId = channelId;
            this.conversationId = conversationId;
            this.choices = choices;
        }
    }

    public readonly struct DialogueFinishedSignal
    {
        public readonly string channelId;
        public readonly Conversation conversation;

        public DialogueFinishedSignal(string channelId, Conversation conversation)
        {
            this.channelId = channelId;
            this.conversation = conversation;
        }
    }
}
