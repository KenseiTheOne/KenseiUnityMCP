using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace Kensei.UnityMcp.Transport
{
    internal interface IServerHandler
    {
        /// <summary>Called on a connection thread; must not touch Unity API.</summary>
        JObject BuildHello(JArray completed);

        /// <summary>Called on a connection thread for every authenticated request; must not touch Unity API.</summary>
        void OnRequest(Connection connection, JToken id, string method, JObject parameters);

        void OnError(Exception e);
    }

    /// <summary>
    /// Loopback TCP listener. Owns the connections and the recent results of requests carried over a domain reload.
    /// All threads are background threads that poll with finite timeouts, so <see cref="Stop"/> always finishes.
    /// </summary>
    internal sealed class Server
    {
        const int AcceptPollMicros = 100_000;
        /// <summary>Bridges reconnect within seconds of a reload; this only bounds how long results are re-sent.</summary>
        static readonly TimeSpan CompletedTtl = TimeSpan.FromMinutes(2);

        readonly object _lock = new object();
        readonly List<Connection> _connections = new List<Connection>();
        readonly List<JObject> _completed = new List<JObject>(); // { id, response, at (UTC ticks) }
        TcpListener _listener;
        Thread _acceptThread;
        int _unauthenticated;
        volatile bool _stopping;

        public Server(string token, IServerHandler handler)
        {
            Token = token;
            Handler = handler;
        }

        public string Token { get; }
        public IServerHandler Handler { get; }
        public int Port { get; private set; }
        public bool Stopping => _stopping;

        /// <summary>Binds 127.0.0.1:<paramref name="preferredPort"/>, falling back to an ephemeral port.</summary>
        public void Start(int preferredPort)
        {
            // No ReuseAddress: on macOS Mono it lets several processes listen on one port silently (M0).
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, preferredPort);
                _listener.Start();
            }
            catch (SocketException) when (preferredPort != 0)
            {
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
            }
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "KenseiUnityMCP accept" };
            _acceptThread.Start();
        }

        /// <summary>Lets connections flush queued messages, then closes everything within <paramref name="timeoutMs"/>.</summary>
        public void Stop(int timeoutMs = 500)
        {
            if (_stopping) return;
            _stopping = true;
            var clock = Stopwatch.StartNew();
            try { _listener?.Stop(); } catch { /* already stopped */ }

            Connection[] connections;
            lock (_lock) connections = _connections.ToArray();
            // A connection may be listed but not started yet (accept raced with Stop); Join would throw.
            foreach (var c in connections)
                if (c.Thread.IsAlive) c.Thread.Join(Math.Max(0, timeoutMs - (int)clock.ElapsedMilliseconds));
            foreach (var c in connections) c.ForceClose();
            _acceptThread?.Join(Math.Max(50, timeoutMs - (int)clock.ElapsedMilliseconds));
        }

        public void Broadcast(JObject message)
        {
            lock (_lock)
                foreach (var c in _connections)
                    if (c.Authenticated) c.Send(message);
        }

        /// <summary>
        /// Delivers the result of a request carried over a domain reload. Several bridges may be connected and only the
        /// one that started the call knows its id (ids are UUIDs, others ignore it), and that one may not have reconnected
        /// yet. So the result goes to every connected client and into every hello until <see cref="CompletedTtl"/> passes.
        /// </summary>
        public void DeliverCompleted(JToken id, JObject response)
        {
            lock (_lock)
            {
                foreach (var c in _connections)
                    if (c.Authenticated && c.IsOpen) c.Send(response);
                _completed.Add(new JObject { ["id"] = id.DeepClone(), ["response"] = response, ["at"] = DateTime.UtcNow.Ticks });
            }
        }

        static bool IsFresh(JObject completed) =>
            completed["at"] is JValue at && at.Type == JTokenType.Integer
            && DateTime.UtcNow - new DateTime((long)at, DateTimeKind.Utc) < CompletedTtl;

        public void RestoreCompleted(IEnumerable<JObject> entries)
        {
            lock (_lock) _completed.AddRange(entries.Where(IsFresh));
        }

        /// <summary>The results still worth persisting across a domain reload.</summary>
        public List<JObject> FreshCompleted()
        {
            lock (_lock)
            {
                _completed.RemoveAll(e => !IsFresh(e));
                return new List<JObject>(_completed);
            }
        }

        internal void OnAuthenticated(Connection connection)
        {
            lock (_lock)
            {
                _unauthenticated--;
                connection.MarkAuthenticated();
                _completed.RemoveAll(e => !IsFresh(e));
                var completed = new JArray();
                foreach (var entry in _completed)
                    completed.Add(new JObject { ["id"] = entry["id"], ["response"] = entry["response"] });
                // Marked and greeted under the lock so a concurrent DeliverCompleted cannot overtake the hello.
                connection.Send(Handler.BuildHello(completed));
            }
        }

        internal void Remove(Connection connection)
        {
            lock (_lock)
            {
                if (_connections.Remove(connection) && !connection.Authenticated) _unauthenticated--;
            }
        }

        internal void ReportError(Exception e) => Handler.OnError(e);

        void AcceptLoop()
        {
            while (!_stopping)
            {
                try
                {
                    if (!_listener.Server.Poll(AcceptPollMicros, SelectMode.SelectRead)) continue;
                    var socket = _listener.AcceptSocket();
                    socket.NoDelay = true;
                    var connection = new Connection(socket, this);
                    lock (_lock)
                    {
                        if (_stopping || _unauthenticated >= Handshake.MaxUnauthenticated)
                        {
                            socket.Close();
                            continue;
                        }
                        _unauthenticated++;
                        _connections.Add(connection);
                    }
                    connection.Start();
                }
                catch (Exception) when (_stopping) { }
                catch (ObjectDisposedException) { return; }
                catch (Exception e)
                {
                    Handler.OnError(e);
                    Thread.Sleep(50);
                }
            }
        }
    }
}
