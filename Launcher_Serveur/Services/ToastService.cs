using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Launcher_Serveur.Services
{
    public class Toast
    {
        public int Id;
        public string Text;
        public string Kind; // info, success, warning, error
    }

    /// <summary>Petits messages temporaires en bas de l'écran.</summary>
    public class ToastService
    {
        private readonly List<Toast> toasts = new List<Toast>();
        private int nextId;
        public event Action Changed;

        public IReadOnlyList<Toast> Items { get { lock (toasts) return toasts.ToList(); } }

        public void Show(string text, string kind = "info", int seconds = 4)
        {
            var t = new Toast { Id = ++nextId, Text = text, Kind = kind };
            lock (toasts) { toasts.Add(t); if (toasts.Count > 5) toasts.RemoveAt(0); }
            Raise();
            Task.Delay(seconds * 1000).ContinueWith(_ => Dismiss(t.Id));
        }

        public void Success(string text) { Show(text, "success"); }
        public void Error(string text) { Show(text, "error", 7); }
        public void Error(Exception ex) { Show(ex.Message, "error", 7); }

        public void Dismiss(int id)
        {
            lock (toasts) toasts.RemoveAll(x => x.Id == id);
            Raise();
        }

        private void Raise()
        {
            var h = Changed;
            if (h != null) h();
        }
    }
}
