'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const ROOT = path.join(__dirname, '..', '..');
const source = (relative) => {
  const file = path.join(ROOT, relative);
  assert.ok(fs.existsSync(file), relative + ' exists');
  return fs.readFileSync(file, 'utf8');
};

test('the resume asks the server for the backlog it missed while suspended', () => {
  const app = source('WhatsappApp/App.xaml.cs');
  // WP8.1 freezes the process when the app is backgrounded. The server queues
  // what arrives, and a resume that only pings never asks for the queue. The
  // resume must ask for the backlog before it says the phone is available.
  assert.match(app, /AskForBacklogAsync\(\)/);
  // The backlog ask must come before the presence, so the messages arrive
  // before the phone tells WhatsApp it is here.
  const askIndex = app.indexOf('AskForBacklogAsync()');
  const presenceIndex = app.indexOf('SendPresenceAsync("available")');
  assert.ok(askIndex > 0 && presenceIndex > 0, 'both calls exist');
  assert.ok(askIndex < presenceIndex, 'the backlog is asked before the presence');
});

test('the backlog ask is guarded against a dead socket', () => {
  const connection = source('WhatsappApp/Services/NativeConnection.cs');
  // The method must check the session is open before sending, like every
  // other send on this class.
  assert.match(connection, /public async Task AskForBacklogAsync\(\)/);
  assert.match(connection, /if \(session == null \|\| !session\.IsOpen\) return;/);
  // It sends the same stanza the answer to `offline_preview` sends.
  assert.match(connection, /ClientState\.OfflineBatch\(\)/);
});