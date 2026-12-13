using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Launcher_Serveur.Services
{
    public enum DialogKind { Confirm, Alert, Prompt, Code }

    public class DialogRequest
    {
        public DialogKind Kind;
        public string Title;
        public string Message;
        public string OkText = "OK";
        public bool Danger;
        public string Input = "";
        public string Code;
        public List<InviteAddress> Addresses = new List<InviteAddress>();
        public TaskCompletionSource<object> Result = new TaskCompletionSource<object>();
    }

    /// <summary>Boîtes de dialogue intégrées à la page (confirmation, message, saisie, code d'invitation).</summary>
    public class DialogService
    {
        private readonly Queue<DialogRequest> queue = new Queue<DialogRequest>();
        public DialogRequest Current { get; private set; }
        public event Action Changed;

        private Task<object> Enqueue(DialogRequest r)
        {
            if (Current == null) Current = r; else queue.Enqueue(r);
            Raise();
            return r.Result.Task;
        }

        public async Task<bool> Confirm(string title, string message, string okText = "Confirmer", bool danger = false)
        {
            return (bool)(await Enqueue(new DialogRequest { Kind = DialogKind.Confirm, Title = title, Message = message, OkText = okText, Danger = danger }) ?? false);
        }

        public Task Alert(string title, string message)
        {
            return Enqueue(new DialogRequest { Kind = DialogKind.Alert, Title = title, Message = message });
        }

        public async Task<string> Prompt(string title, string message, string initial = "", string okText = "OK")
        {
            return (string)await Enqueue(new DialogRequest { Kind = DialogKind.Prompt, Title = title, Message = message, Input = initial, OkText = okText });
        }

        public Task ShowCode(string userName, string code)
        {
            var r = new DialogRequest { Kind = DialogKind.Code, Title = "Code d'invitation pour " + userName, Code = code };
            try { r.Addresses = InviteCode.Decode(code).Addresses; } catch { }
            return Enqueue(r);
        }

        public void Close(object result)
        {
            var r = Current;
            if (r == null) return;
            Current = queue.Count > 0 ? queue.Dequeue() : null;
            r.Result.TrySetResult(result);
            Raise();
        }

        private void Raise()
        {
            var h = Changed;
            if (h != null) h();
        }
    }
}
