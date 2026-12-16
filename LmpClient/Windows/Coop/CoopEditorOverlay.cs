using LmpClient.Base;
using LmpClient.Systems.Coop;
using UnityEngine;

namespace LmpClient.Windows.Coop
{
    /// <summary>
    /// LunaCoop building together: the name of the player holding a part, drawn next to it in the editor.
    /// No window, just a label.
    /// </summary>
    public class CoopEditorOverlay : Window<CoopEditorOverlay>
    {
        private GUIStyle _label;

        public override bool Display
        {
            get => CoopEditorSystem.Active && CoopEditorSystem.Singleton.Joined;
            set { }
        }

        protected override void DrawGui()
        {
            var cam = EditorLogic.fetch != null ? EditorLogic.fetch.editorCamera : null;
            if (cam == null) return;
            foreach (var kv in CoopEditorSystem.Singleton.GhostLabels())
            {
                var screen = cam.WorldToScreenPoint(kv.Value);
                if (screen.z <= 0) continue;
                var size = _label.CalcSize(new GUIContent(kv.Key));
                var rect = new Rect(screen.x + 14, Screen.height - screen.y - size.y - 6, size.x + 10, size.y + 4);
                GUI.Label(rect, kv.Key, _label);
            }
        }

        protected override void DrawWindowContent(int windowId) { }

        public override void SetStyles()
        {
            _label = new GUIStyle(Skin.label) { fontSize = 13, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _label.normal.textColor = Color.black;
            var tex = new Texture2D(1, 1);
            tex.SetPixel(0, 0, CoopEditorSystem.PartnerColor);
            tex.Apply();
            _label.normal.background = tex;
        }

        public override void CheckWindowLock() { }
        public override void RemoveWindowLock() { }
    }
}
