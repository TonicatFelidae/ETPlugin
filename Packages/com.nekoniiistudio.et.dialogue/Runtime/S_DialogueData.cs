using System;
using System.Collections.Generic;
using UnityEngine.Events;

namespace ET.Module.Dialogue
{
    public class Conversation
    {
        public string ID; // ID of this conversation: example cv_talk1, cv_talk2, n3_sacrifice
        public string conversationType; // CSV column 1: talk, chat, call, nara, etc.
        public List<Dialogue> dialogues; // speaker and their content, may have multi line
        public List<DialogueChoice> choices; // optional CSV-driven player choices
        public string nextConversationId; // optional Next[id] auto-chain on finish
        public string finishEventId; // optional Event[id] fired on finish
        public UnityAction onStart;
        public UnityAction onFinish;
        public SpeakerType speakerType;

        public Conversation()
        {
            dialogues = new List<Dialogue>();
            choices = new List<DialogueChoice>();
            speakerType = SpeakerType.Default;
        }

        public Conversation(string _ID, List<Dialogue> _dialogues)
        {
            ID = _ID;
            dialogues = _dialogues;
            choices = new List<DialogueChoice>();
            onStart = null;
            onFinish = null;
            speakerType = SpeakerType.Default;
        }

        public Conversation SetSpeaker(SpeakerType speakerType)
        {
            this.speakerType = speakerType;
            return this;
        }

        public Conversation SetOnStart(UnityAction onStart)
        {
            this.onStart = onStart;
            return this;
        }

        public Conversation SetOnFinish(UnityAction onFinish)
        {
            this.onFinish = onFinish;
            return this;
        }
    }

    public struct Dialogue
    {
        public string ID; // Speaker
        public string actionCode; // [action]
        public string content; // Content use "//" to interrupt conversations

        public Dialogue(string iD, string actionCode, string content)
        {
            ID = iD;
            this.actionCode = actionCode;
            this.content = content;
        }
    }

    public struct DialogueChoice
    {
        public string text;
        public string nextConversationId; // target conversation ID, or "END" / empty to finish
        public string eventId; // optional gameplay event triggered when selected

        public DialogueChoice(string text, string nextConversationId, string eventId = "")
        {
            this.text = text;
            this.nextConversationId = nextConversationId;
            this.eventId = eventId;
        }
    }

    [Serializable]
    public class ChannelState
    {
        public string channelId;
        public string currentConversationId;
        public int currentLineIndex;
        public bool isPlaying;
        public bool isWaitingForChoice;
        public List<string> completedConversationIds = new List<string>();

        public ChannelState() { }

        public ChannelState(string channelId)
        {
            this.channelId = channelId;
        }
    }

    [Serializable]
    public class DialogueSaveSnapshot
    {
        public List<ChannelState> channels = new List<ChannelState>();
    }

    public enum SpeakerType
    {
        Default,
        NaraBox,
        SingleConverstion,
    }
}
