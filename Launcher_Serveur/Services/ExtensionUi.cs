using System.Threading.Tasks;
using Launcher_Serveur.Core.Extensions;
using Launcher_Serveur.Sdk;

namespace Launcher_Serveur.Services
{
    /// <summary>Services d'interface pour les composants des extensions (@inject IExtensionUi).</summary>
    public class ExtensionUi : IExtensionUi
    {
        private readonly ToastService toasts;
        private readonly DialogService dialogs;
        private readonly NativeService native;
        private readonly ExtensionManager manager;

        public ExtensionUi(ToastService toasts, DialogService dialogs, NativeService native, ExtensionManager manager)
        {
            this.toasts = toasts;
            this.dialogs = dialogs;
            this.native = native;
            this.manager = manager;
        }

        public void Success(string message) { toasts.Success(message); }
        public void Error(string message) { toasts.Error(message); }
        public Task<bool> ConfirmAsync(string title, string message, string okLabel) { return dialogs.Confirm(title, message, okLabel); }
        public Task AlertAsync(string title, string message) { return dialogs.Alert(title, message); }
        public bool Copy(string text) { return native.Copy(text); }
        public void OpenUrl(string url) { native.Open(url); }
        public bool IsDesktop { get { return native.IsDesktop; } }
        public IExtensionHost HostFor(string extensionId) { return manager.Host(extensionId); }
    }
}
