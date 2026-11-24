// The ONE sanctioned network path in TypingRecorder. A bounded, explicit,
// user-consented HTTPS POST to the configured Groq endpoint, ported from
// apps/local-web/ai.ts (prepareAI + GroqRunner). Nothing here runs unless the
// user has turned AI on in Settings AND approved this specific request in the
// preview dialog; there is no background inference, no retry, no telemetry and
// no second URL.
//
// Shape:
//   Prepare() is PURE and does no network. It redacts the source (and optional
//   writing style) with the existing Redaction masker, builds the exact request
//   body with the sibling MiniJson writer, and returns an AiPreparation whose
//   OutgoingText / Model / EndpointHost / Redactions are what the preview dialog
//   shows the user. What is previewed (prep.RequestJson) is byte-for-byte what
//   Run() sends; the API key is NEVER part of that body, only the Authorization
//   header added at send time.
//   Run() performs the blocking request on a caller-supplied background thread.
//   Cancel() (invoked by the Cancel button and on vault lock) and a watchdog
//   timer both Abort() the in-flight request for a hard deadline / cancel-on-lock.
//
// Concurrency: the single-in-flight gate and the 6-requests/60s sliding window
// are STATIC, so they hold across the two entry points (Program.cs review and
// LibraryPanel per-entry), each of which constructs its own AiClient and shows a
// modal dialog. (Adversarial-review correction: a per-instance window would reset
// every time the review dialog is reopened.)
//
// Safety: provider bodies, headers, keys and raw exceptions are never surfaced or
// logged; every non-200 and every transport failure maps to a fixed, generic
// message. Response bytes are hard-capped (96 KB) and the extracted text is
// re-redacted before it is returned. Port of GroqRunner, C# 5, no new assembly
// reference beyond System.dll (HttpWebRequest).
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace TypingRecorder {

    /// <summary>A single AI transformation the user asked for.</summary>
    internal sealed class AiRequest {
        internal AiAction Action;
        internal string SourceText;
        internal string StyleText;
    }

    /// <summary>
    /// The pure result of Prepare(): exactly what leaves the machine. OutgoingText
    /// is the human-readable preview; RequestJson is the literal POST body (never
    /// containing the key); Redactions is how many secrets the masker removed.
    /// </summary>
    internal sealed class AiPreparation {
        internal string OutgoingText;
        internal int Redactions;
        internal string Model;
        internal string EndpointHost;
        internal string RequestJson;
    }

    /// <summary>
    /// The outcome of Run(). Provider failures fill ErrorMessage and set Ok=false;
    /// they never throw. Cancelled distinguishes a user/lock cancel from an error.
    /// </summary>
    internal sealed class AiResult {
        internal bool Ok;
        internal string Text;
        internal bool Truncated;
        internal int Redactions;
        internal bool Cancelled;
        internal string ErrorMessage;
    }

    /// <summary>
    /// Prepares and runs the one sanctioned Groq request. See the file header for
    /// the consent, concurrency and safety guarantees.
    /// </summary>
    internal sealed class AiClient {

        // ---- Fixed limits (ported from ai.ts) ---------------------------------
        const int MaxSourceChars = 12000;     // prepareAI: v.text.length > 12_000
        const int MaxStyleChars = 20000;      // prepareAI: styleInstructions.length > 20_000
        const int MaxContentChars = 32000;    // run: returned text.length > 32_000
        const int MaxResponseBytes = 96000;   // run: streamed size > 96_000
        const int DeadlineMs = 12000;         // run: 12 s timeout / watchdog
        const int RateLimitCount = 6;         // run: six requests per minute
        const double Temperature = 0.3;
        const int MaxCompletionTokens = 1200;

        // Fixed, generic user messages. Never include provider bytes, headers or keys.
        const string MsgBadInput = "Choose an AI action and supply between 1 and 12,000 characters.";
        const string MsgStyleTooLarge = "Writing profile is too large.";
        const string MsgNotPrepared = "Nothing was prepared to send.";
        const string MsgDisabled = "AI is off. Enable it in Settings before sending text.";
        const string MsgNoKey = "No AI key is configured. Add one in Settings before sending text.";
        const string MsgBusy = "An AI request is already running. Cancel it or wait for it to finish.";
        const string MsgRateLimited = "Local AI limit reached: six requests per minute.";
        const string MsgCancelled = "AI request cancelled; no result was saved.";
        const string MsgTimedOut = "Groq request timed out. No retry was sent and no result was saved.";
        const string MsgUnreachable = "Could not reach Groq securely. Check your connection; your original text is unchanged.";
        const string MsgTooBig = "Groq response exceeded the safety limit.";
        const string MsgBadJson = "Groq returned invalid JSON.";
        const string MsgBadResponse = "Groq returned an invalid text response.";
        const string MsgAuth = "Groq rejected the key or model permissions. Check the local connection settings.";
        const string MsgProviderRate = "Groq rate limit reached. Wait before trying again; no automatic retries are made.";
        const string MsgBadModel = "Groq rejected the model or request. Check the model ID in Settings.";
        const string MsgUnavailable = "Groq is unavailable. Your original text is unchanged.";

        // ---- Shared (static) gate + rate window -------------------------------
        // One in-flight request across the whole process, and one sliding 60 s
        // window, so both entry points share the limit instead of each getting a
        // fresh one. All three are touched only under Gate.
        static readonly object Gate = new object();
        static readonly List<long> Recent = new List<long>();   // admission ticks (UTC)
        static bool InFlight;
        static bool TlsConfigured;
        static readonly long WindowTicks = 60L * TimeSpan.TicksPerSecond;

        // ---- Per-instance request state ---------------------------------------
        // _active is the request this instance is driving, so Cancel()/watchdog can
        // Abort() it. volatile because Cancel() runs on the UI thread while Run()
        // runs on a background thread.
        volatile HttpWebRequest _active;
        volatile bool _cancelled;
        volatile bool _timedOut;

        /// <summary>True while this client is driving a request (for the owning UI).</summary>
        internal bool Busy {
            get { return _active != null; }
        }

        // -----------------------------------------------------------------------
        // Prepare: pure, no network. Build exactly what would leave the machine.
        // -----------------------------------------------------------------------
        internal AiPreparation Prepare(AiRequest req, AiSettings s, out string error) {
            error = null;
            if (req == null || req.SourceText == null
                    || req.SourceText.Trim().Length == 0
                    || req.SourceText.Length > MaxSourceChars) {
                error = MsgBadInput;
                return null;
            }
            string style = req.StyleText != null ? req.StyleText : "";
            if (style.Length > MaxStyleChars) {
                error = MsgStyleTooLarge;
                return null;
            }

            // Redact exactly what the preview will show and what the body will carry.
            int srcCount;
            int styleCount;
            string cleanText = Redaction.Mask(req.SourceText, out srcCount);
            string cleanStyle = Redaction.Mask(style, out styleCount);

            string model = (s != null && !string.IsNullOrEmpty(s.Model))
                ? s.Model : AiSettingsStore.DefaultModel;

            // System message: guardrail + action instruction. AiActions.System()
            // already ends with the trailing space from the ai.ts literal, so the
            // two parts are concatenated directly (NO extra separator) to reproduce
            // the original system string byte-for-byte.
            string system = AiActions.System() + AiActions.Instruction(req.Action);

            // User message content is itself a JSON object (as in prepareAI's
            // JSON.stringify({text, writingPreferences?})).
            Dictionary<string, object> userObj = new Dictionary<string, object>();
            userObj["text"] = cleanText;
            if (!string.IsNullOrEmpty(cleanStyle)) userObj["writingPreferences"] = cleanStyle;
            string userContent = MiniJson.Write(userObj);

            Dictionary<string, object> systemMsg = new Dictionary<string, object>();
            systemMsg["role"] = "system";
            systemMsg["content"] = system;
            Dictionary<string, object> userMsg = new Dictionary<string, object>();
            userMsg["role"] = "user";
            userMsg["content"] = userContent;
            List<object> messages = new List<object>();
            messages.Add(systemMsg);
            messages.Add(userMsg);

            // Full request body. The key is deliberately absent; it is added only as
            // the Authorization header in Run(), so it is never previewed or logged.
            Dictionary<string, object> body = new Dictionary<string, object>();
            body["model"] = model;
            body["messages"] = messages;
            body["temperature"] = Temperature;
            body["max_completion_tokens"] = MaxCompletionTokens;
            body["stream"] = false;
            string requestJson = MiniJson.Write(body);

            string host;
            try { host = new Uri(AiSettingsStore.Endpoint).Host; }
            catch { host = AiSettingsStore.Endpoint; }

            string outgoing = cleanText;
            if (!string.IsNullOrEmpty(cleanStyle)) {
                outgoing = cleanText + Environment.NewLine + Environment.NewLine
                    + "Writing preferences:" + Environment.NewLine + cleanStyle;
            }

            AiPreparation prep = new AiPreparation();
            prep.OutgoingText = outgoing;
            prep.Redactions = srcCount + styleCount;
            prep.Model = model;
            prep.EndpointHost = host;
            prep.RequestJson = requestJson;
            return prep;
        }

        // -----------------------------------------------------------------------
        // Run: the blocking request. Call on a ThreadPool / background thread.
        // -----------------------------------------------------------------------
        internal AiResult Run(AiPreparation prep, AiSettings s) {
            if (prep == null || prep.RequestJson == null) return Fail(MsgNotPrepared);
            if (s == null || !s.Enabled) return Fail(MsgDisabled);
            if (string.IsNullOrEmpty(s.ApiKey)) return Fail(MsgNoKey);

            // Admission: single in-flight + sliding 6/60s window, all under Gate.
            long now = DateTime.UtcNow.Ticks;
            lock (Gate) {
                if (InFlight) return Fail(MsgBusy);
                PruneRecent(now);
                if (Recent.Count >= RateLimitCount) return Fail(MsgRateLimited);
                Recent.Add(now);
                InFlight = true;
            }

            _cancelled = false;
            _timedOut = false;
            _active = null;
            System.Threading.Timer watchdog = null;
            try {
                EnsureTls();

                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(AiSettingsStore.Endpoint);
                request.Method = "POST";
                request.ContentType = "application/json";
                request.Accept = "application/json";
                request.Headers[HttpRequestHeader.Authorization] = "Bearer " + s.ApiKey;
                request.AllowAutoRedirect = false;   // port of redirect:'error'
                request.KeepAlive = false;
                request.Timeout = DeadlineMs;
                request.ReadWriteTimeout = DeadlineMs;
                _active = request;

                // Hard deadline / cancel-on-lock backstop: Abort() the request.
                watchdog = new System.Threading.Timer(WatchdogTick, request, DeadlineMs,
                    System.Threading.Timeout.Infinite);

                byte[] payload = Encoding.UTF8.GetBytes(prep.RequestJson);
                request.ContentLength = payload.Length;
                using (Stream rs = request.GetRequestStream()) {
                    rs.Write(payload, 0, payload.Length);
                }

                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse()) {
                    int status = (int)response.StatusCode;
                    if (status < 200 || status >= 300) {
                        DrainStream(response);
                        return MapStatus(status);
                    }
                    bool exceeded;
                    byte[] bodyBytes = ReadCappedBody(response, out exceeded);
                    if (_cancelled) return CancelledResult();
                    if (_timedOut) return Fail(MsgTimedOut);
                    if (exceeded) return Fail(MsgTooBig);
                    AiResult parsed = ParseResponse(prep, bodyBytes);
                    // Final cancel checkpoint (port of GroqRunner's post-redaction
                    // aborted check): a cancel that landed during parse/redact wins.
                    if (_cancelled) return CancelledResult();
                    return parsed;
                }
            } catch (WebException wex) {
                if (_cancelled) return CancelledResult();
                if (_timedOut || wex.Status == WebExceptionStatus.Timeout) return Fail(MsgTimedOut);
                HttpWebResponse er = wex.Response as HttpWebResponse;
                if (er != null) {
                    int st = (int)er.StatusCode;
                    DrainStream(er);
                    try { er.Close(); } catch { }
                    return MapStatus(st);
                }
                // Never echo the raw transport error.
                return Fail(MsgUnreachable);
            } catch (Exception) {
                if (_cancelled) return CancelledResult();
                if (_timedOut) return Fail(MsgTimedOut);
                return Fail(MsgUnreachable);
            } finally {
                if (watchdog != null) { try { watchdog.Dispose(); } catch { } }
                _active = null;
                lock (Gate) { InFlight = false; }
            }
        }

        /// <summary>Abort the in-flight request (Cancel button, or cancel-on-lock).</summary>
        internal void Cancel() {
            _cancelled = true;
            HttpWebRequest r = _active;
            if (r != null) {
                try { r.Abort(); } catch { }
            }
        }

        // ---- Helpers ----------------------------------------------------------

        // Watchdog callback: mark timed-out and hard-abort the request.
        void WatchdogTick(object state) {
            _timedOut = true;
            HttpWebRequest r = state as HttpWebRequest;
            if (r == null) r = _active;
            if (r != null) {
                try { r.Abort(); } catch { }
            }
        }

        // Ensure TLS 1.2 (+1.3 where available) once, since the exe ships no
        // app.config and would otherwise use the runtime default SecurityProtocol.
        static void EnsureTls() {
            if (TlsConfigured) return;
            lock (Gate) {
                if (TlsConfigured) return;
                try {
                    ServicePointManager.SecurityProtocol =
                        ServicePointManager.SecurityProtocol | SecurityProtocolType.Tls12;
                } catch { }
                try {
                    // Tls13 has value 12288; the enum member may be absent on the
                    // 4.7.2 target and unsupported on the OS, so add it by value and
                    // swallow any NotSupportedException.
                    ServicePointManager.SecurityProtocol =
                        ServicePointManager.SecurityProtocol | (SecurityProtocolType)12288;
                } catch { }
                TlsConfigured = true;
            }
        }

        // Drop admission ticks older than the 60 s window. Caller holds Gate.
        static void PruneRecent(long nowTicks) {
            long cutoff = nowTicks - WindowTicks;
            for (int i = Recent.Count - 1; i >= 0; i--) {
                if (Recent[i] <= cutoff) Recent.RemoveAt(i);
            }
        }

        // Read the body with a hard byte cap; stop early on cancel / timeout.
        byte[] ReadCappedBody(HttpWebResponse response, out bool exceeded) {
            exceeded = false;
            Stream s = response.GetResponseStream();
            if (s == null) return new byte[0];
            using (s) {
                MemoryStream ms = new MemoryStream();
                byte[] chunk = new byte[8192];
                int total = 0;
                while (true) {
                    int read = s.Read(chunk, 0, chunk.Length);
                    if (read <= 0) break;
                    total += read;
                    if (total > MaxResponseBytes) { exceeded = true; break; }
                    ms.Write(chunk, 0, read);
                    if (_cancelled || _timedOut) break;
                }
                return ms.ToArray();
            }
        }

        // Read and discard an error body (bounded) so the socket closes cleanly.
        static void DrainStream(HttpWebResponse response) {
            try {
                Stream s = response.GetResponseStream();
                if (s == null) return;
                using (s) {
                    byte[] buf = new byte[4096];
                    int total = 0;
                    while (true) {
                        int read = s.Read(buf, 0, buf.Length);
                        if (read <= 0) break;
                        total += read;
                        if (total > MaxResponseBytes) break;
                    }
                }
            } catch { }
        }

        // Extract choices[0].message.content + finish_reason, validate, re-redact.
        static AiResult ParseResponse(AiPreparation prep, byte[] bodyBytes) {
            string bodyText;
            try { bodyText = Encoding.UTF8.GetString(bodyBytes); }
            catch { return Fail(MsgBadJson); }

            object data;
            try { data = MiniJson.Parse(bodyText); }      // throws FormatException on malformed
            catch { return Fail(MsgBadJson); }
            if (data == null) return Fail(MsgBadJson);

            object choices = MiniJson.Get(data, "choices");
            object first = MiniJson.At(choices, 0);
            object message = MiniJson.Get(first, "message");
            string content = MiniJson.Str(MiniJson.Get(message, "content"));
            string finish = MiniJson.Str(MiniJson.Get(first, "finish_reason"));

            if (content == null || content.Trim().Length == 0 || content.Length > MaxContentChars)
                return Fail(MsgBadResponse);

            int outCount;
            string safe = Redaction.Mask(content, out outCount);

            AiResult r = new AiResult();
            r.Ok = true;
            r.Text = safe;
            r.Truncated = (finish == "length");
            r.Redactions = prep.Redactions + outCount;
            r.Cancelled = false;
            r.ErrorMessage = null;
            return r;
        }

        // Map a non-2xx status to a fixed, safe message. 3xx (redirect-as-error,
        // since AllowAutoRedirect is off) and any other status fall through to the
        // generic "unavailable".
        static AiResult MapStatus(int status) {
            if (status == 401 || status == 403) return Fail(MsgAuth);
            if (status == 429) return Fail(MsgProviderRate);
            if (status == 400 || status == 404) return Fail(MsgBadModel);
            return Fail(MsgUnavailable);
        }

        static AiResult Fail(string message) {
            AiResult r = new AiResult();
            r.Ok = false;
            r.Text = null;
            r.Truncated = false;
            r.Redactions = 0;
            r.Cancelled = false;
            r.ErrorMessage = message;
            return r;
        }

        static AiResult CancelledResult() {
            AiResult r = new AiResult();
            r.Ok = false;
            r.Text = null;
            r.Truncated = false;
            r.Redactions = 0;
            r.Cancelled = true;
            r.ErrorMessage = MsgCancelled;
            return r;
        }
    }
}
