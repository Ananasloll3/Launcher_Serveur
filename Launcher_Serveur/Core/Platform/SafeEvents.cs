using System;

namespace Launcher_Serveur.Core.Platform
{
    /// <summary>
    /// Déclenche un événement abonné par abonné. Une erreur chez l'un (une page fermée entre-temps, une extension
    /// boguée…) n'empêche pas les autres de recevoir l'événement, et ne remonte pas dans le thread qui l'a déclenché :
    /// ces événements partent souvent du thread qui lit la console d'un serveur, où une erreur fermerait le programme.
    /// </summary>
    public static class SafeEvents
    {
        /// <summary>Appelé pour chaque erreur d'un abonné (journal), si défini.</summary>
        public static Action<Exception> Error;

        public static void Raise(Action handler)
        {
            if (handler == null) return;
            foreach (Action d in handler.GetInvocationList())
            {
                try { d(); } catch (Exception ex) { Report(ex); }
            }
        }

        public static void Raise<T>(Action<T> handler, T a)
        {
            if (handler == null) return;
            foreach (Action<T> d in handler.GetInvocationList())
            {
                try { d(a); } catch (Exception ex) { Report(ex); }
            }
        }

        public static void Raise<T1, T2>(Action<T1, T2> handler, T1 a, T2 b)
        {
            if (handler == null) return;
            foreach (Action<T1, T2> d in handler.GetInvocationList())
            {
                try { d(a, b); } catch (Exception ex) { Report(ex); }
            }
        }

        public static void Raise<T1, T2, T3>(Action<T1, T2, T3> handler, T1 a, T2 b, T3 c)
        {
            if (handler == null) return;
            foreach (Action<T1, T2, T3> d in handler.GetInvocationList())
            {
                try { d(a, b, c); } catch (Exception ex) { Report(ex); }
            }
        }

        private static void Report(Exception ex)
        {
            try { Error?.Invoke(ex); } catch { }
        }
    }
}
