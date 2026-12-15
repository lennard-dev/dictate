using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Scribe.App.Diagnostics;
using Scribe.Core.Pipeline;

namespace Scribe.App.Online;

/// <summary>
/// Live transcription with Deepgram Nova-3 through its EU endpoint. Only exists when the user saved
/// a key and switched online transcription on. Sends the recording and the user's vocabulary (as
/// spelling hints), nothing else, and opts out of Deepgram's use of the audio for training.
/// Neither audio nor text is logged.
/// </summary>
internal sealed class DeepgramRecognizer(string apiKey) : IOnlineRecognizer
{
    private const string Host = "api.eu.deepgram.com";

    // "multi" understands German and English in one sentence. No smart_format: with "multi" it
    // rewrites plain words as numbers. No endpointing: it closes the sentence at every pause and
    // puts a full stop there, which is what makes dictation read choppy.
    private const string Query =
        "model=nova-3&language=multi&encoding=linear16&sample_rate=16000&channels=1" +
        "&interim_results=true&endpointing=false&punctuate=true&mip_opt_out=true";

    // Deepgram allows 500 tokens of keyterms; 40 terms stay below that.
    private const int MaxKeyterms = 40;

    private volatile string _keyterms = "";

    /// <summary>Names and terms to listen for, most important first. Used from the next recording on.</summary>
    public IReadOnlyList<string> Keyterms
    {
        set => _keyterms = string.Concat(value.Take(MaxKeyterms).Select(t => "&keyterm=" + Uri.EscapeDataString(t)));
    }

    public IOnlineTranscription Start() => new Transcription(apiKey, _keyterms, dropKeyterms: () => _keyterms = "");

    /// <summary>
    /// Checks the key with half a second of silence. Problem is null when it works; Refused means the
    /// key itself is wrong (as opposed to, say, no internet right now).
    /// </summary>
    public async Task<(bool Refused, string? Problem)> VerifyAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{Host}/v1/listen?model=nova-3&language=multi&mip_opt_out=true")
            {
                Content = new ByteArrayContent(SilentWav()),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Token", apiKey);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            using var response = await http.SendAsync(request).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return (false, null);
            bool refused = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
            return (refused, Explain(response.StatusCode));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return (false, "Deepgram could not be reached. Check the internet connection.");
        }
    }

    /// <summary>Half a second of 16 kHz mono 16-bit silence.</summary>
    private static byte[] SilentWav()
    {
        const int Rate = 16_000, Data = Rate;
        using var wav = new MemoryStream();
        using var w = new BinaryWriter(wav);
        w.Write("RIFF"u8); w.Write(36 + Data); w.Write("WAVEfmt "u8); w.Write(16);
        w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(Data); w.Write(new byte[Data]);
        return wav.ToArray();
    }

    private static string Explain(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => "the Deepgram API key was refused.",
        HttpStatusCode.Forbidden => "this Deepgram key may not use Nova-3.",
        HttpStatusCode.PaymentRequired => "the Deepgram account has no credit left.",
        HttpStatusCode.TooManyRequests => "Deepgram's rate limit is reached.",
        _ => $"Deepgram answered {(int)status}.",
    };

    /// <summary>
    /// One recording over one WebSocket: audio queues in a channel (so nothing said while connecting
    /// is lost), a sender and a receiver run in the background, and <see cref="Result"/> waits for the rest.
    /// </summary>
    private sealed class Transcription : IOnlineTranscription
    {
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
        // After the release. Normally a few hundred milliseconds; past this the local model is quicker.
        private static readonly TimeSpan ResultTimeout = TimeSpan.FromSeconds(3);

        private static readonly byte[] CloseStream = Encoding.UTF8.GetBytes("""{"type":"CloseStream"}""");

        private readonly Channel<byte[]> _audio = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
        private readonly CancellationTokenSource _cancel = new();
        private readonly Task<string> _run;
        private long _completedAt;

        public Transcription(string apiKey, string keyterms, Action dropKeyterms)
        {
            _run = Task.Run(() => RunAsync(apiKey, keyterms, dropKeyterms));
            // Seen through Failed and Result; without this a dropped recording would raise it later.
            _run.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        public event Action<string>? Draft;

        public bool Failed => _run.IsFaulted || _run.IsCanceled;

        public void Send(float[] samples)
        {
            var bytes = new byte[samples.Length * 2];
            for (int i = 0; i < samples.Length; i++)
            {
                short s = (short)Math.Clamp(samples[i] * 32767f, short.MinValue, short.MaxValue);
                bytes[2 * i] = (byte)s;
                bytes[2 * i + 1] = (byte)(s >> 8);
            }
            _audio.Writer.TryWrite(bytes);
        }

        public void Complete()
        {
            _completedAt = Stopwatch.GetTimestamp();
            _audio.Writer.TryComplete();
        }

        public string Result()
        {
            var left = ResultTimeout - Stopwatch.GetElapsedTime(_completedAt);
            // An earlier dictation may have kept the caller busy past the deadline while the answer arrived.
            if (left < TimeSpan.Zero) left = TimeSpan.Zero;
            if (Task.WaitAny([_run], left) < 0)
                throw new TimeoutException("Deepgram took too long to answer.");
            return _run.GetAwaiter().GetResult();
        }

        private async Task<string> RunAsync(string apiKey, string keyterms, Action dropKeyterms)
        {
            var clock = Stopwatch.StartNew();
            using var socket = await ConnectAsync(apiKey, keyterms, dropKeyterms).ConfigureAwait(false);
            Log.Info($"Deepgram connected in {clock.ElapsedMilliseconds} ms");

            var sending = SendAllAsync(socket);
            string text = await ReceiveAllAsync(socket).ConfigureAwait(false);
            await sending.ConfigureAwait(false);
            return text;
        }

        private async Task<ClientWebSocket> ConnectAsync(string apiKey, string keyterms, Action dropKeyterms)
        {
            try
            {
                return await OpenAsync(apiKey, keyterms).ConfigureAwait(false);
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.BadRequest && keyterms.Length > 0)
            {
                // Too many tokens, or a term it does not accept: better without hints than not at all.
                Log.Warn("Deepgram refused the vocabulary hints; going on without them");
                dropKeyterms();
                return await OpenAsync(apiKey, "").ConfigureAwait(false);
            }
        }

        private async Task<ClientWebSocket> OpenAsync(string apiKey, string keyterms)
        {
            var socket = new ClientWebSocket();
            try
            {
                socket.Options.SetRequestHeader("Authorization", $"Token {apiKey}");
                socket.Options.CollectHttpResponseDetails = true;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
                timeout.CancelAfter(ConnectTimeout);
                await socket.ConnectAsync(new Uri($"wss://{Host}/v1/listen?{Query}{keyterms}"), timeout.Token).ConfigureAwait(false);
                return socket;
            }
            catch (Exception e)
            {
                var status = socket.HttpStatusCode;
                socket.Dispose();
                if (status != 0) throw new HttpRequestException(Explain(status), null, status);
                if (e is OperationCanceledException && !_cancel.IsCancellationRequested)
                    throw new TimeoutException("Deepgram could not be reached in time.");
                throw;
            }
        }

        private async Task SendAllAsync(ClientWebSocket socket)
        {
            await foreach (byte[] bytes in _audio.Reader.ReadAllAsync(_cancel.Token).ConfigureAwait(false))
                await socket.SendAsync(bytes, WebSocketMessageType.Binary, true, _cancel.Token).ConfigureAwait(false);
            await socket.SendAsync(CloseStream, WebSocketMessageType.Text, true, _cancel.Token).ConfigureAwait(false);
        }

        /// <summary>Collects the final pieces until Deepgram sends its closing summary.</summary>
        private async Task<string> ReceiveAllAsync(ClientWebSocket socket)
        {
            var final = new StringBuilder();
            var message = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(), _cancel.Token).ConfigureAwait(false);
                if (part.MessageType == WebSocketMessageType.Close)
                    throw new WebSocketException($"Deepgram closed the connection early ({(int?)socket.CloseStatus}).");
                message.Write(buffer, 0, part.Count);
                if (!part.EndOfMessage) continue;

                using var json = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                message.SetLength(0);
                var root = json.RootElement;
                string? type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "Metadata") return final.ToString();
                if (type != "Results") continue;

                string text = root.GetProperty("channel").GetProperty("alternatives")[0].GetProperty("transcript").GetString()?.Trim() ?? "";
                if (text.Length == 0) continue;
                string soFar = final.Length == 0 ? text : $"{final} {text}";
                if (root.GetProperty("is_final").GetBoolean())
                {
                    final.Clear();
                    final.Append(soFar);
                }
                Draft?.Invoke(soFar);
            }
        }

        public void Dispose()
        {
            _audio.Writer.TryComplete();
            _cancel.Cancel();
        }
    }
}
