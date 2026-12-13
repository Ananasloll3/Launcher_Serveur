using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Launcher_Serveur.Core.Extensions.Isolation
{
    /// <summary>Erreur renvoyée par l'autre côté du canal (l'extension, ou le launcher).</summary>
    public class RpcException : Exception
    {
        public RpcException(string message) : base(message) { }
    }

    /// <summary>
    /// Canal entre le launcher et une extension isolée : un message JSON par ligne, dans les deux sens.
    ///   requête      {"id":1,"m":"nom","p":{…}}
    ///   réponse      {"id":1,"r":…}   ou   {"id":1,"e":"message d'erreur"}
    ///   notification {"m":"nom","p":{…}}           (sans réponse, traitées dans l'ordre d'arrivée)
    /// Les requêtes reçues sont traitées en parallèle : une action longue n'empêche pas les autres messages de passer.
    /// </summary>
    public sealed class RpcChannel : IDisposable
    {
        public static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly StreamReader reader;
        private readonly Stream output;
        private readonly object writeLock = new object();
        private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new ConcurrentDictionary<long, TaskCompletionSource<JsonElement>>();
        private readonly BlockingCollection<(string Method, JsonElement Params)> notifications = new BlockingCollection<(string, JsonElement)>();
        private readonly ConcurrentDictionary<long, long> responseMarks = new ConcurrentDictionary<long, long>();
        private long nextId;
        private long receivedNotes, handledNotes;
        private volatile bool closed;

        /// <summary>Requête reçue : (méthode, paramètres) → résultat (sérialisé en JSON), ou exception.</summary>
        public Func<string, JsonElement, Task<object>> OnRequest { get; set; }
        /// <summary>Notification reçue.</summary>
        public Action<string, JsonElement> OnNotify { get; set; }
        /// <summary>Le canal est fermé (l'autre côté est parti).</summary>
        public event Action Closed;

        public bool IsClosed { get { return closed; } }

        public RpcChannel(Stream input, Stream output)
        {
            reader = new StreamReader(input, new UTF8Encoding(false));
            this.output = output;
        }

        public void Start()
        {
            new Thread(ReadLoop) { IsBackground = true, Name = "Canal extension (lecture)" }.Start();
            new Thread(NotifyLoop) { IsBackground = true, Name = "Canal extension (notifications)" }.Start();
        }

        private void ReadLoop()
        {
            try
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    JsonElement msg;
                    try { using (var doc = JsonDocument.Parse(line)) msg = doc.RootElement.Clone(); }
                    catch { continue; }
                    Dispatch(msg);
                }
            }
            catch { }
            Close();
            try { reader.Dispose(); } catch { }
        }

        private void Dispatch(JsonElement msg)
        {
            JsonElement idEl, mEl, pEl;
            bool hasId = msg.TryGetProperty("id", out idEl) && idEl.ValueKind == JsonValueKind.Number;
            bool hasMethod = msg.TryGetProperty("m", out mEl) && mEl.ValueKind == JsonValueKind.String;
            JsonElement p = msg.TryGetProperty("p", out pEl) ? pEl : default;

            if (hasMethod && !hasId)
            {
                Interlocked.Increment(ref receivedNotes);
                try { notifications.Add((mEl.GetString(), p)); } catch { }
                return;
            }
            if (hasMethod)
            {
                long id = idEl.GetInt64();
                string method = mEl.GetString();
                Task.Run(async () =>
                {
                    try
                    {
                        object result = OnRequest == null ? null : await OnRequest(method, p);
                        Send(new { id, r = result });
                    }
                    catch (Exception ex)
                    {
                        while (ex is AggregateException && ex.InnerException != null) ex = ex.InnerException;
                        Send(new { id, e = ex.Message });
                    }
                });
                return;
            }
            if (hasId)
            {
                TaskCompletionSource<JsonElement> tcs;
                if (!pending.TryRemove(idEl.GetInt64(), out tcs)) return;
                responseMarks[idEl.GetInt64()] = Interlocked.Read(ref receivedNotes);
                JsonElement e, r;
                if (msg.TryGetProperty("e", out e) && e.ValueKind == JsonValueKind.String) tcs.TrySetException(new RpcException(e.GetString()));
                else tcs.TrySetResult(msg.TryGetProperty("r", out r) ? r : default);
            }
        }

        private void NotifyLoop()
        {
            try
            {
                foreach (var n in notifications.GetConsumingEnumerable())
                {
                    try { OnNotify?.Invoke(n.Method, n.Params); } catch { }
                    Interlocked.Increment(ref handledNotes);
                }
            }
            catch { }
        }

        private void Send(object message)
        {
            if (closed) return;
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, Json) + "\n");
            try
            {
                lock (writeLock)
                {
                    output.Write(bytes, 0, bytes.Length);
                    output.Flush();
                }
            }
            catch { Close(); }
        }

        /// <summary>Envoie une requête et attend la réponse (exception RpcException si l'autre côté a échoué, TimeoutException si trop long).</summary>
        /// <param name="drain">
        /// Attendre que les notifications reçues avant la réponse soient traitées (journal en direct d'une action).
        /// Seulement depuis du code qui n'est pas lui-même appelé par une notification.
        /// </param>
        public async Task<JsonElement> CallAsync(string method, object parameters, TimeSpan? timeout = null, bool drain = false)
        {
            if (closed) throw new RpcException("L'extension ne tourne pas.");
            long id = Interlocked.Increment(ref nextId);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending[id] = tcs;
            Send(new { id, m = method, p = parameters });
            try
            {
                if (timeout != null)
                {
                    var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout.Value)).ConfigureAwait(false);
                    if (done != tcs.Task)
                    {
                        pending.TryRemove(id, out _);
                        throw new TimeoutException("Pas de réponse au bout de " + (int)timeout.Value.TotalSeconds + " secondes.");
                    }
                }
                var result = await tcs.Task.ConfigureAwait(false);
                long mark;
                if (drain && responseMarks.TryGetValue(id, out mark))
                {
                    for (int i = 0; i < 100 && Interlocked.Read(ref handledNotes) < mark && !closed; i++) await Task.Delay(20).ConfigureAwait(false);
                }
                return result;
            }
            finally { responseMarks.TryRemove(id, out _); }
        }

        public async Task<T> CallAsync<T>(string method, object parameters, TimeSpan? timeout = null, bool drain = false)
        {
            var r = await CallAsync(method, parameters, timeout, drain).ConfigureAwait(false);
            return r.ValueKind == JsonValueKind.Undefined || r.ValueKind == JsonValueKind.Null ? default(T) : r.Deserialize<T>(Json);
        }

        /// <summary>Appel bloquant (pour les propriétés et méthodes synchrones du SDK).</summary>
        public T Call<T>(string method, object parameters, TimeSpan? timeout = null)
        {
            return Task.Run(() => CallAsync<T>(method, parameters, timeout ?? TimeSpan.FromSeconds(30))).GetAwaiter().GetResult();
        }

        public void Notify(string method, object parameters)
        {
            Send(new { m = method, p = parameters });
        }

        private void Close()
        {
            if (closed) return;
            closed = true;
            notifications.CompleteAdding();
            foreach (var p in pending.Values) p.TrySetException(new RpcException("L'extension s'est arrêtée."));
            pending.Clear();
            try { Closed?.Invoke(); } catch { }
        }

        /// <summary>
        /// Ferme le canal. Seul le côté écriture est fermé ici : l'autre côté voit la fin et s'arrête, ce qui termine
        /// la lecture en cours (fermer la lecture pendant qu'un fil lit peut bloquer sous Linux).
        /// </summary>
        public void Dispose()
        {
            Close();
            try { output.Dispose(); } catch { }
        }
    }

    /// <summary>Petits utilitaires de lecture des paramètres JSON.</summary>
    public static class Rpc
    {
        public static string Str(this JsonElement e, string name)
        {
            JsonElement v;
            return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }

        public static int Int(this JsonElement e, string name, int fallback = 0)
        {
            JsonElement v;
            return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : fallback;
        }

        public static bool Bool(this JsonElement e, string name)
        {
            JsonElement v;
            return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.True;
        }

        public static JsonElement Get(this JsonElement e, string name)
        {
            JsonElement v;
            return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out v) ? v : default;
        }

        public static T As<T>(this JsonElement e)
        {
            return e.ValueKind == JsonValueKind.Undefined || e.ValueKind == JsonValueKind.Null ? default(T) : e.Deserialize<T>(RpcChannel.Json);
        }
    }
}
