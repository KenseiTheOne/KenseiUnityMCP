using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace Kensei.UnityMcp.Transport
{
    /// <summary>
    /// One client socket, served by its own background thread: reads via <see cref="Socket.Poll"/> with a short
    /// timeout (a blocking read would hang domain unload; NetworkStream.ReadTimeout breaks the stream on Mono)
    /// and writes whatever other threads queued with <see cref="Send"/>. Never touches Unity API.
    /// </summary>
    internal sealed class Connection
    {
        const int PollMicros = 10_000; // also bounds the latency of queued writes
        /// <summary>A client that stops reading is dropped after this, instead of wedging its thread (and queue) forever.</summary>
        const int SendTimeoutMs = 10_000;
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        readonly Socket _socket;
        readonly Server _server;
        readonly ConcurrentQueue<byte[]> _outgoing = new ConcurrentQueue<byte[]>();
        readonly Thread _thread;
        volatile bool _authenticated;
        volatile bool _closed;

        public Connection(Socket socket, Server server)
        {
            _socket = socket;
            _socket.SendTimeout = SendTimeoutMs; // a timed-out Send throws SocketException, which closes the connection
            _server = server;
            _thread = new Thread(Run) { IsBackground = true, Name = "KenseiUnityMCP client" };
        }

        public bool Authenticated => _authenticated;
        public bool IsOpen => !_closed;
        public Thread Thread => _thread;

        public void Start() => _thread.Start();

        /// <summary>Called by the server under its lock, right before the hello reply is queued.</summary>
        internal void MarkAuthenticated() => _authenticated = true;

        /// <summary>Thread-safe; the message is written by the connection thread.</summary>
        public void Send(JObject message)
        {
            if (_closed) return;
            _outgoing.Enqueue(Utf8.GetBytes(Json.Serialize(message) + "\n"));
        }

        /// <summary>Aborts any blocked send; used only when a graceful stop timed out.</summary>
        public void ForceClose()
        {
            _closed = true;
            try { _socket.Close(); } catch { /* already closed */ }
        }

        void Run()
        {
            var framer = new LineFramer(Handshake.PreAuthMaxLineBytes);
            var buffer = new byte[64 * 1024];
            var deadline = Stopwatch.StartNew();
            try
            {
                while (!_server.Stopping && !_closed)
                {
                    Flush();
                    if (!_authenticated && deadline.ElapsedMilliseconds > Handshake.TimeoutMs) break;
                    if (!_socket.Poll(PollMicros, SelectMode.SelectRead)) continue;

                    var read = _socket.Receive(buffer);
                    if (read == 0) break; // peer closed
                    framer.Append(buffer, 0, read);
                    if (!_authenticated && Handshake.LooksLikeHttp(framer.Pending)) break;

                    while (!_closed && framer.TryReadLine(out var line))
                    {
                        if (_authenticated) HandleRequest(line);
                        else if (!Authenticate(line, framer)) _closed = true;
                    }
                }
                Flush(); // deliver the last queued messages (hello rejection, reloading event)
            }
            catch (LineTooLongException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (Exception e) { _server.ReportError(e); }
            finally
            {
                _closed = true;
                try { _socket.Shutdown(SocketShutdown.Both); } catch { /* not connected */ }
                try { _socket.Close(); } catch { /* already closed */ }
                _server.Remove(this);
            }
        }

        bool Authenticate(string line, LineFramer framer)
        {
            var verdict = Handshake.Evaluate(line, _server.Token);
            switch (verdict.Verdict)
            {
                case HandshakeVerdict.Accept:
                    framer.MaxLineBytes = Handshake.PostAuthMaxLineBytes;
                    _server.OnAuthenticated(this);
                    return true;
                case HandshakeVerdict.Reject:
                    Send(Messages.HelloRejected(verdict.Error));
                    Flush();
                    return false;
                default:
                    return false;
            }
        }

        void HandleRequest(string line)
        {
            var request = Json.TryParseObject(line);
            if (request == null || (string)(request["type"] as JValue) != "request")
            {
                Send(Messages.Error(request?["id"], Messages.ErrorCodes.InvalidParams, "expected a JSON request object"));
                return;
            }
            var id = request["id"];
            var method = request["method"] as JValue;
            if (id == null || method == null || method.Type != JTokenType.String)
            {
                Send(Messages.Error(id, Messages.ErrorCodes.InvalidParams, "request needs 'id' and 'method'"));
                return;
            }
            var parameters = request["params"] as JObject ?? new JObject();
            _server.Handler.OnRequest(this, id, (string)method, parameters);
        }

        void Flush()
        {
            while (_outgoing.TryDequeue(out var bytes))
            {
                var sent = 0;
                while (sent < bytes.Length) sent += _socket.Send(bytes, sent, bytes.Length - sent, SocketFlags.None);
            }
        }
    }
}
