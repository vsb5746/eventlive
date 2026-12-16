// EventStudio guest page: the event room on the guest site (D-117). The same few calls as the SignalR connection the
// PC's own guest server uses (invoke, on, start, onreconnected, onclose, state), over a plain WebSocket, so guest.js
// works with either. Messages: {i, m, a} → {i, r} or {i, x}; the room pushes {e, a}.
(function (root) {
  'use strict';
  var DELAYS = [0, 2000, 5000, 10000, 20000, 30000]; // as withAutomaticReconnect on the PC (then gives up: onclose)
  var PING_MS = 25000;

  function RoomSocket(path, WS) {
    this.path = path;
    this.WS = WS || root.WebSocket;
    this.state = 'Disconnected';
    this.handlers = {};
    this.pending = {};
    this.next = 1;
    this.closedFns = [];
    this.reconnectedFns = [];
    this.ws = null;
    this.ping = null;
  }

  RoomSocket.prototype.url = function () {
    var l = root.location;
    return (l.protocol === 'http:' ? 'ws:' : 'wss:') + '//' + l.host + this.path;
  };
  RoomSocket.prototype.on = function (name, fn) { (this.handlers[name] = this.handlers[name] || []).push(fn); };
  RoomSocket.prototype.onclose = function (fn) { this.closedFns.push(fn); };
  RoomSocket.prototype.onreconnected = function (fn) { this.reconnectedFns.push(fn); };

  RoomSocket.prototype.open = function () {
    var self = this;
    return new Promise(function (resolve, reject) {
      var ws, opened = false;
      try { ws = new self.WS(self.url()); } catch (e) { reject(e); return; }
      self.ws = ws;
      ws.onopen = function () {
        opened = true;
        self.state = 'Connected';
        clearInterval(self.ping);
        self.ping = setInterval(function () { try { ws.send('ping'); } catch (e) { /* closing */ } }, PING_MS);
        resolve();
      };
      ws.onmessage = function (ev) { self.receive(ev.data); };
      ws.onclose = function () {
        clearInterval(self.ping);
        if (self.ws !== ws) return;
        self.ws = null;
        self.failPending();
        if (!opened) { reject(new Error('Could not connect.')); return; }
        if (self.state === 'Connected') self.reconnect(0);
      };
    });
  };

  RoomSocket.prototype.start = function () {
    if (this.state !== 'Disconnected') return Promise.reject(new Error('Already started.'));
    this.state = 'Connecting';
    var self = this;
    return this.open().catch(function (e) { self.state = 'Disconnected'; throw e; });
  };

  RoomSocket.prototype.reconnect = function (attempt) {
    var self = this;
    if (attempt >= DELAYS.length) { this.state = 'Disconnected'; this.closedFns.forEach(function (f) { f(); }); return; }
    this.state = 'Reconnecting';
    setTimeout(function () {
      if (self.state !== 'Reconnecting') return;
      self.open().then(function () {
        self.reconnectedFns.forEach(function (f) { f(); });
      }, function () { self.reconnect(attempt + 1); });
    }, DELAYS[attempt]);
  };

  RoomSocket.prototype.stop = function () {
    this.state = 'Disconnected';
    clearInterval(this.ping);
    var ws = this.ws;
    this.ws = null;
    this.failPending();
    if (ws) try { ws.close(); } catch (e) { /* already closed */ }
    return Promise.resolve();
  };

  RoomSocket.prototype.failPending = function () {
    var p = this.pending;
    this.pending = {};
    Object.keys(p).forEach(function (k) { p[k].reject(new Error('Connection lost.')); });
  };

  RoomSocket.prototype.invoke = function (method) {
    var args = Array.prototype.slice.call(arguments, 1), self = this;
    if (this.state !== 'Connected' || !this.ws) return Promise.reject(new Error('Not connected.'));
    var id = this.next++;
    return new Promise(function (resolve, reject) {
      self.pending[id] = { resolve: resolve, reject: reject };
      try { self.ws.send(JSON.stringify({ i: id, m: method, a: args })); } catch (e) { delete self.pending[id]; reject(e); }
    });
  };

  RoomSocket.prototype.receive = function (data) {
    if (data === 'pong') return;
    var msg;
    try { msg = JSON.parse(data); } catch (e) { return; }
    if (!msg) return;
    if (msg.e) {
      (this.handlers[msg.e] || []).forEach(function (f) { f(msg.a); });
      return;
    }
    var p = this.pending[msg.i];
    if (!p) return;
    delete this.pending[msg.i];
    if (msg.x) p.reject(new Error(msg.x)); else p.resolve(msg.r);
  };

  root.EsRoomSocket = RoomSocket;
  if (typeof module === 'object' && module.exports) module.exports = RoomSocket;
})(typeof window !== 'undefined' ? window : globalThis);
