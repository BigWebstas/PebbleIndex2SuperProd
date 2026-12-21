// Phone side of the Index2SP watch app. Keeps a WebSocket to the timeline page's address (falling
// back to polling its /data), packs each snapshot small enough for the watch, serves the watch
// older and newer pages of the timeline and the full text of an entry, and carries out its
// pause / resume / cancel through POST /data.
// Plain ES5: PebbleKit JS runtimes differ between phone apps.

var MAX_TIMERS = 8;
var PAGE = 15;          // entries per message, and in the live head
var KNOWN_ENTRIES = 1000; // entries kept here, for opening one without another request
var POLL_MS = 15000;
var FS = '\x1f';
var RS = '\x1e';

var settings = loadSettings();
var socket = null;
var wsFailures = 0;
var wsPath = ''; // the page address itself; '/live' on Index2SP 1.62.0
var retryTimer = null;
var retryDelay = 5000;
var pollTimer = null;
var lastSnapshot = null;
var lastSnapshotAt = 0;

// ---- Settings ---------------------------------------------------------------------------------

function loadSettings() {
  try { return JSON.parse(localStorage.getItem('settings')) || {}; } catch (e) { return {}; }
}

// The address as entered, tidied: scheme added, trailing slash and /data or /live dropped.
function enteredUrl() {
  var url = (settings.url || '').trim().replace(/\/+$/, '').replace(/\/(data|live)$/i, '');
  if (url && !/^https?:\/\//i.test(url)) url = 'https://' + url;
  return url;
}

// Where the timeline page actually is: the address itself when a proxy serves the page at its
// root (an IIS site that forwards / to Index2SP's /timeline/), else that address + /timeline.
// Found by asking each for /data, and remembered until the settings change.
var pageUrl = settings.pageFor === enteredUrl() ? settings.page : null;

function resolvePage(done) {
  var url = enteredUrl();
  var candidates = /\/timeline$/i.test(url) ? [url, url.replace(/\/timeline$/i, '')] : [url, url + '/timeline'];
  var offline = false;
  (function next(i) {
    if (i >= candidates.length) return done(offline ? 'Offline' : 'Timeline not found');
    request('GET', candidates[i] + '/data?limit=1', null, function (status, body) {
      if (status === 401) return done('Wrong password');
      if (status === 200 && /"entries"/.test(body)) {
        pageUrl = candidates[i];
        settings.page = pageUrl;
        settings.pageFor = url;
        localStorage.setItem('settings', JSON.stringify(settings));
        return done(null);
      }
      if (status === 0) offline = true;
      next(i + 1);
    });
  })(0);
}

function escapeHtml(s) {
  return String(s || '').replace(/[&<>"']/g, function (c) {
    return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
  });
}

function configPage() {
  return '<!DOCTYPE html><html><head><meta name="viewport" content="width=device-width,initial-scale=1">' +
    '<title>Index2SP</title><style>' +
    'body{font-family:sans-serif;margin:0;padding:20px;background:#f4f4f6;color:#222}' +
    'label{display:block;margin:18px 0 6px;font-weight:bold}' +
    'input,select{width:100%;box-sizing:border-box;padding:10px;font-size:16px;border:1px solid #bbb;border-radius:6px;background:#fff}' +
    'p{font-size:14px;color:#555}button{margin-top:24px;width:100%;padding:12px;font-size:17px;border:0;' +
    'border-radius:6px;background:#0055aa;color:#fff}</style></head><body>' +
    '<h2>Index2SP</h2>' +
    '<p>The address you open the timeline page at, and its password. The timeline page has to be ' +
    'enabled in the Index2SP tray menu.</p>' +
    '<label for="url">Server address</label>' +
    '<input id="url" type="url" autocapitalize="off" autocorrect="off" placeholder="https://index2sp.example.com" value="' +
    escapeHtml(settings.url) + '">' +
    '<label for="password">Timeline password</label>' +
    '<input id="password" type="password" placeholder="' +
    (settings.password ? 'Unchanged' : '12 characters or more') + '">' +
    '<label for="theme">Theme</label>' +
    '<select id="theme"><option value="0"' + (settings.theme === 1 ? '' : ' selected') + '>Light</option>' +
    '<option value="1"' + (settings.theme === 1 ? ' selected' : '') + '>Dark</option></select>' +
    '<button id="save">Save</button>' +
    '<script>document.getElementById("save").onclick=function(){' +
    'var r={url:document.getElementById("url").value,password:document.getElementById("password").value,' +
    'theme:Number(document.getElementById("theme").value)};' +
    'location.href="pebblejs://close#"+encodeURIComponent(JSON.stringify(r));};</script>' +
    '</body></html>';
}

Pebble.addEventListener('showConfiguration', function () {
  Pebble.openURL('data:text/html;charset=utf-8,' + encodeURIComponent(configPage()));
});

Pebble.addEventListener('webviewclosed', function (e) {
  if (!e || !e.response) return;
  var r;
  try { r = JSON.parse(decodeURIComponent(e.response)); } catch (x) { return; }
  var sameServer = String(r.url || '').trim() === settings.url && !r.password;
  settings = {
    url: String(r.url || '').trim(), password: r.password ? String(r.password) : settings.password,
    theme: r.theme === 1 ? 1 : 0,
    page: sameServer ? settings.page : undefined, pageFor: sameServer ? settings.pageFor : undefined,
  };
  update({ Theme: settings.theme });
  if (sameServer) { localStorage.setItem('settings', JSON.stringify(settings)); return; }
  pageUrl = null;
  localStorage.setItem('settings', JSON.stringify(settings));
  wsFailures = 0;
  retryDelay = 5000;
  connect();
});

// ---- Sending to the watch ---------------------------------------------------------------------
// Timers, status and theme: only the latest value matters, so they're merged while a message is
// in flight. Pages and details: each one is an answer the watch is waiting for, so they queue.

var pending = {};
var known = {};   // what the watch has, or will have once the message in flight lands
var queue = [];
var inFlight = false;
var failures = 0;

function update(fields) {
  for (var k in fields) {
    if (fields[k] !== known[k] || k in pending) pending[k] = fields[k];
  }
  flush();
}

function enqueue(msg) {
  queue.push(msg);
  flush();
}

function flush() {
  if (inFlight) return;
  var out, keys = [];
  if (queue.length) {
    out = queue.shift();
  } else {
    var msg = pending;
    keys = Object.keys(msg).filter(function (k) { return msg[k] !== known[k]; });
    pending = {};
    if (!keys.length) return;
    out = {};
    keys.forEach(function (k) { out[k] = msg[k]; known[k] = msg[k]; });
  }
  inFlight = true;
  Pebble.sendAppMessage(out, function () {
    inFlight = false;
    failures = 0;
    flush();
  }, function () {
    inFlight = false;
    if (keys.length) {
      keys.forEach(function (k) {
        known[k] = undefined;
        if (!(k in pending)) pending[k] = out[k];
      });
    } else {
      queue.unshift(out);
    }
    if (++failures <= 5) return setTimeout(flush, 1000 * failures);
    // The watch isn't taking messages (still starting, or gone). Forget what it has, so the next
    // update sends everything again instead of assuming it arrived.
    console.log('Index2SP: the watch is not answering; will resend on the next update');
    queue = [];
    known = {};
    lastHead = null;
    failures = 0;
  });
}

// ---- Packing ----------------------------------------------------------------------------------

function utf8Length(s) {
  var n = 0;
  for (var i = 0; i < s.length; i++) {
    var c = s.charCodeAt(i);
    if (c < 0x80) n += 1;
    else if (c < 0x800) n += 2;
    else if (c >= 0xD800 && c < 0xDC00) { n += 4; i++; }
    else n += 3;
  }
  return n;
}

// Trims to `max` UTF-8 bytes (the watch's buffer size less the terminator), whole characters only.
function clip(s, max, keepNewlines) {
  s = String(s == null ? '' : s).replace(keepNewlines ? /[\x00-\x09\x0b-\x1f]+/g : /[\x00-\x1f]+/g, ' ').trim();
  if (utf8Length(s) <= max) return s;
  var out = '';
  var bytes = 0;
  for (var i = 0; i < s.length; i++) {
    var c = s.charCodeAt(i);
    var ch = s.charAt(i);
    var n = c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
    if (c >= 0xD800 && c < 0xDC00) { ch = s.substr(i, 2); n = 4; }
    if (bytes + n > max - 3) break;
    out += ch;
    bytes += n;
    i += ch.length - 1;
  }
  return out.replace(/\s+$/, '') + '...';
}

function mark(state) {
  return state === 'ok' ? '+' : state === 'failed' ? 'x' : state === 'queued' ? '~' : '-';
}

function entryTitle(e) {
  if (e.transcription) return e.transcription;
  var first = (e.actions || [])[0];
  return first ? first.text : 'Webhook';
}

function stamp(at) {
  var d = new Date(at);
  return isNaN(d) ? '' : d.toLocaleString();
}

// The full story of one entry, for its page on the watch.
function entryDetail(e) {
  var lines = [];
  if (e.transcription) lines.push(e.transcription, '');
  (e.actions || []).forEach(function (a) {
    lines.push(mark(a.state) + ' ' + a.kind + ': ' + a.text);
    (a.details || []).forEach(function (d) { lines.push('   ' + d.label + ': ' + d.value); });
  });
  if (e.rejected > 1) lines.push('Turned away ' + e.rejected + ' times');
  if (e.sortedBy) lines.push('Sorted by ' + e.sortedBy + (e.sortingFailed ? ' (failed)' : ''));
  if (e.client) lines.push('From ' + e.client);
  lines.push(stamp(e.at));
  return lines.join('\n');
}

function entryFailed(e) {
  return !!e.failed || (e.actions || []).some(function (a) { return a.state === 'failed'; });
}

var entriesById = {};
var entryIds = [];

function remember(entries) {
  (entries || []).forEach(function (e) {
    if (!(e.id in entriesById)) entryIds.push(e.id);
    entriesById[e.id] = e;
  });
  while (entryIds.length > KNOWN_ENTRIES) delete entriesById[entryIds.shift()];
}

function packEntries(entries) {
  return (entries || []).slice(0, PAGE + 1).map(function (e) {
    return [e.id, clip(entryTitle(e), 39), Math.round(Date.parse(e.at) / 1000), entryFailed(e) ? 1 : 0].join(FS);
  }).join(RS);
}

// `age` is how long ago the snapshot arrived, so a re-send doesn't rewind running timers.
function packTimers(s, age) {
  return (s.timers || []).slice(0, MAX_TIMERS).map(function (t) {
    var left = t.paused ? t.leftMs : Math.max(0, t.leftMs - age);
    return [clip(t.id, 47), clip(t.title, 39), Math.round(left / 1000), Math.round(t.durationMs / 1000),
      t.paused ? 1 : 0].join(FS);
  }).join(RS);
}

var MODE_HEAD = 0, MODE_OLDER = 1, MODE_NEWER = 2;
var lastHead = null;

function sendPage(entries, mode, more) {
  enqueue({ Entries: packEntries(entries), Mode: mode, More: more ? 1 : 0 });
}

function onSnapshot(s) {
  lastSnapshot = s;
  lastSnapshotAt = Date.now();
  remember(s.entries);
  update({ Timers: packTimers(s, 0), Status: s.timersEnabled === false ? 'off' : '' });
  var head = packEntries(s.entries) + '|' + (s.more ? 1 : 0);
  if (head !== lastHead) {
    lastHead = head;
    sendPage(s.entries, MODE_HEAD, s.more);
  }
}

// Puts the watch back in line with the server after an action failed.
function resendLast(status) {
  if (!lastSnapshot) return update({ Status: status });
  known.Timers = undefined;
  update({ Timers: packTimers(lastSnapshot, Date.now() - lastSnapshotAt), Status: status });
}

function detailLimit() {
  try { return Pebble.getActiveWatchInfo().platform === 'aplite' ? 399 : 1023; } catch (e) { return 399; }
}

// ---- Pages --------------------------------------------------------------------------------------

function fetchEntries(query, done) {
  request('GET', '/data?' + query, null, function (status, body) {
    var s = null;
    if (status === 200) { try { s = JSON.parse(body); } catch (e) { } }
    if (!s) update({ Status: clip(errorFrom(status, body), 40) });
    else remember(s.entries);
    done(s);
  });
}

function sendOlder(id) {
  fetchEntries('before=' + id + '&limit=' + PAGE, function (s) {
    if (s) sendPage(s.entries, MODE_OLDER, s.more);
    else sendPage([], MODE_OLDER, true); // nothing came; the watch tries again later
  });
}

// The page just above `id`. The server answers newest first, so ask for everything newer (up to
// 200) and take the oldest of it; further up than that, ids are close to consecutive.
function sendNewer(id) {
  fetchEntries('after=' + id + '&limit=200', function (s) {
    if (!s) return sendPage([], MODE_NEWER, true);
    if (!s.more) {
      var all = s.entries || [];
      return sendPage(all.slice(Math.max(0, all.length - PAGE)), MODE_NEWER, all.length > PAGE);
    }
    fetchEntries('after=' + id + '&before=' + (id + PAGE + 1) + '&limit=' + PAGE, function (w) {
      sendPage(w ? w.entries : [], MODE_NEWER, true);
    });
  });
}

function sendDetail(id) {
  function send(e) {
    enqueue({ DetailId: id, Detail: e ? clip(entryDetail(e), detailLimit(), true) : 'Couldn\'t load this one.' });
  }
  if (entriesById[id]) return send(entriesById[id]);
  fetchEntries('before=' + (id + 1) + '&limit=1', function (s) {
    var e = s && s.entries && s.entries[0];
    send(e && e.id === id ? e : null);
  });
}

// ---- Talking to Index2SP ----------------------------------------------------------------------

var B64 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';

function base64Utf8(s) {
  var bytes = unescape(encodeURIComponent(s));
  var out = '';
  for (var i = 0; i < bytes.length; i += 3) {
    var a = bytes.charCodeAt(i);
    var b = i + 1 < bytes.length ? bytes.charCodeAt(i + 1) : NaN;
    var c = i + 2 < bytes.length ? bytes.charCodeAt(i + 2) : NaN;
    out += B64.charAt(a >> 2) + B64.charAt(((a & 3) << 4) | (isNaN(b) ? 0 : b >> 4)) +
      (isNaN(b) ? '=' : B64.charAt(((b & 15) << 2) | (isNaN(c) ? 0 : c >> 6))) +
      (isNaN(c) ? '=' : B64.charAt(c & 63));
  }
  return out;
}

// `url` is absolute, or a path under the timeline page such as /data.
function request(method, url, body, done) {
  var xhr = new XMLHttpRequest();
  xhr.open(method, /^https?:/i.test(url) ? url : pageUrl + url, true);
  xhr.setRequestHeader('Authorization', 'Basic ' + base64Utf8('pebble:' + settings.password));
  if (body) {
    xhr.setRequestHeader('Content-Type', 'application/json');
    xhr.setRequestHeader('X-Index2SP-Action', '1');
  }
  xhr.timeout = 15000;
  xhr.onload = function () { done(xhr.status, xhr.responseText); };
  xhr.onerror = xhr.ontimeout = function () { done(0, ''); };
  xhr.send(body ? JSON.stringify(body) : null);
}

function errorFrom(status, body) {
  if (status === 0) return 'Offline';
  if (status === 401) return 'Wrong password';
  try { return JSON.parse(body).error.message; } catch (e) { return 'Error ' + status; }
}

function poll() {
  request('GET', '/data?limit=' + PAGE, null, function (status, body) {
    var s = null;
    if (status === 200) { try { s = JSON.parse(body); } catch (e) { } }
    if (s) return onSnapshot(s);
    update({ Status: clip(errorFrom(status, body), 40) });
    if (status === 404) { pageUrl = null; connect(); } // the proxy changed; look again
  });
}

function startPolling() {
  stopPolling();
  poll();
  pollTimer = setInterval(poll, POLL_MS);
}

function stopPolling() {
  if (pollTimer) clearInterval(pollTimer);
  pollTimer = null;
}

function scheduleRetry() {
  clearTimeout(retryTimer);
  retryTimer = setTimeout(connect, retryDelay);
  retryDelay = Math.min(retryDelay * 2, 60000);
}

function connect() {
  clearTimeout(retryTimer);
  stopPolling();
  if (socket) {
    var old = socket;
    socket = null;
    old.onclose = null;
    try { old.close(); } catch (e) { }
  }

  if (!enteredUrl() || !settings.password) {
    update({ Timers: '', Entries: '', Status: 'set up in phone app' });
    return;
  }
  if (!pageUrl) {
    resolvePage(function (error) {
      if (!error) return connect();
      update({ Status: error });
      if (error !== 'Wrong password') scheduleRetry();
    });
    return;
  }
  // Polling covers phone apps without WebSocket, and proxies that won't pass one through.
  if (typeof WebSocket === 'undefined' || wsFailures >= 4) {
    startPolling();
    return;
  }

  var ws;
  try {
    var address = pageUrl.replace(/^http/i, 'ws') + wsPath;
    if (/^wss?:\/\/[^\/]+$/i.test(address)) address += '/';
    ws = new WebSocket(address + '?limit=' + PAGE);
  } catch (e) {
    wsFailures++;
    scheduleRetry();
    return;
  }
  socket = ws;
  var live = false;

  ws.onmessage = function (event) {
    var m;
    try { m = JSON.parse(event.data); } catch (e) { return; }
    if (m.type === 'auth') {
      ws.send(JSON.stringify({ password: settings.password }));
    } else if (m.type === 'snapshot') {
      live = true;
      wsFailures = 0;
      retryDelay = 5000;
      onSnapshot(m);
    }
  };
  ws.onerror = function () { }; // onclose follows
  ws.onclose = function (event) {
    if (socket !== ws) return;
    socket = null;
    if (event && event.code === 1008 && event.reason === 'wrong password') {
      update({ Status: 'Wrong password' });
      return; // retrying won't help until the settings change
    }
    if (!live) {
      wsFailures++;
      wsPath = wsPath ? '' : '/live'; // try the other address next time
    }
    update({ Status: 'Offline' });
    scheduleRetry();
  };
}

// ---- Watch events -----------------------------------------------------------------------------

Pebble.addEventListener('ready', function () {
  update({ Theme: settings.theme === 1 ? 1 : 0 });
  connect();
});

Pebble.addEventListener('appmessage', function (e) {
  var p = e.payload || {};
  if (!p.Action || !pageUrl) return;
  if (p.Action === 'older') return sendOlder(p.EntryId);
  if (p.Action === 'newer') return sendNewer(p.EntryId);
  if (p.Action === 'detail') return sendDetail(p.EntryId);
  request('POST', '/data', { action: p.Action, id: p.TimerId }, function (status, body) {
    if (status !== 200) {
      resendLast(clip(errorFrom(status, body), 40));
      return;
    }
    if (!socket) poll(); // the socket pushes the change by itself
  });
});
