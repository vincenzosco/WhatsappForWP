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

test('the row preview is the newest message, not the last one in the list', () => {
  const dataService = source('WhatsappApp/Services/DataService.cs');
  // The history conversation carries its messages in protobuf order, which is not
  // time order. The preview must pick the one with the greatest timestamp, or the
  // list shows an old line under the newest date. On a tie it keeps the later one:
  // a burst in one second is newest at the end, and all-zero stamps fall to the last.
  assert.match(dataService, /one\.Timestamp >= latest\.Timestamp/);
  assert.doesNotMatch(dataService,
    /row\.Messages\[row\.Messages\.Count - 1\]\.Text/);
});

test('the conversation preview beats the one the row carried', () => {
  const dataService = source('WhatsappApp/Services/DataService.cs');
  // The native row keeps its own copy of the messages, which can lag the live ones
  // this session added. Copying the row words back wrote an old line under the new
  // date every thirty seconds. When the conversation holds messages, its newest is
  // the preview; the row words are only a fallback when it holds none.
  const apply = dataService.indexOf('private void ApplyChat(');
  const refresh = dataService.indexOf('RefreshPreview(message.ChatId);', apply);
  assert.ok(apply > 0 && refresh > 0,
    'ApplyChat re-derives the preview from the conversation, not the row');
  assert.match(dataService,
    /if \(_chatMessages\.TryGetValue\(message\.ChatId, out held\) && held\.Count > 0\)/);
});

test('a chat the server archived is hidden from the list', () => {
  const dataService = source('WhatsappApp/Services/DataService.cs');
  const preferences = source('WhatsappApp/Services/ChatPreferences.cs');
  // The conversation list carries an `Archived` flag. The refresh reads it and
  // hides the row before it is applied, so an archived chat never reaches the list.
  assert.match(dataService, /ChatPreferences\.SetArchived\(chatId, row\.Archived\)/);
  assert.match(dataService, /if \(row\.Archived\) return false/);
  // The preference keeps the flag and hides a row that carries it, alongside the
  // local deletion.
  assert.match(preferences, /public bool Archived/);
  assert.match(preferences, /entry\.Hidden \|\| entry\.Archived/);
});

test('the list is folded for duplicates at load, not only at refresh', () => {
  const dataService = source('WhatsappApp/Services/DataService.cs');
  // The cache and the tails can each hold the same conversation under its other
  // spelling. Folding after the load is what stops a duplicate being drawn before
  // the first refresh (thirty seconds later) gets to it.
  const load = dataService.indexOf('RestoreRowsFromTheirTailsAsync();');
  const fold = dataService.indexOf('FoldDuplicateChats();', load);
  assert.ok(load > 0 && fold > 0, 'the load folds duplicates after the tails restore');
});