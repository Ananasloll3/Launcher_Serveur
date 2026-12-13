using System;

namespace Launcher_Serveur.Core.Platform
{
    /// <summary>Liens venus d'ailleurs (sites de mods, extensions…) : seulement des adresses web.</summary>
    public static class WebLink
    {
        /// <summary>
        /// L'adresse si c'est un lien http(s), sinon null. Un lien « javascript: » affiché dans le launcher ferait tourner
        /// du code dans son interface ; « file: » ouvrirait un fichier du PC.
        /// </summary>
        public static string Safe(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            url = url.Trim();
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u)) return null;
            return u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp ? url : null;
        }
    }
}
