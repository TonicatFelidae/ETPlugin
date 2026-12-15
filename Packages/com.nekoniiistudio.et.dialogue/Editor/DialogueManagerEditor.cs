using UnityEditor;
using UnityEngine;

namespace ET.Module.Dialogue.Editor
{
    [CustomEditor(typeof(DialogueManager))]
    public class DialogueManagerEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();

            DialogueManager manager = (DialogueManager)target;
            EditorGUILayout.Space(8f);

            if (GUILayout.Button("Load Default Types & Events", GUILayout.Height(28f)))
            {
                Undo.RecordObject(manager, "Load Default Dialogue Types & Events");
                manager.LoadDefaultTypesAndEvents();
                EditorUtility.SetDirty(manager);
            }
        }
    }
}
