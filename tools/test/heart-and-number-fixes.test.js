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

const bs = String.fromCharCode(0x5c);
const heartOnFire = bs + 'u2764' + bs + 'uFE0F' + bs + 'U0001F525';

test('the live message name path uses the resolved address, not the masked one', () => {
  const dataService = source('WhatsappApp/Services/DataService.cs');
  // The masked number from the protobuf history is `+39∙∙∙∙∙∙∙∙85`; the
  // resolved one is `+393892672185`. The contact name must go through
  // StatusName.Choose so the complete number wins when both are addresses.
  assert.match(dataService, /StatusName\.Choose\(\s*DisplayNameForJid\(message\.ChatId\), message\.SenderName\)/);
});

test('the heart emoji mapping sends every heart to heart on fire', () => {
  const emoji = source('WhatsappApp/Protocol/Client/EmojiText.cs');
  // The contact's name has a heart on fire (❤️‍🔥). WP8.1 cannot draw the ZWJ
  // sequence as one glyph, but the mapping keeps the fire alongside the heart.
  assert.ok(emoji.includes('0x1F499, "' + heartOnFire + '"'), 'blue heart maps to heart on fire');
  assert.ok(emoji.includes('0x1FA75, "' + heartOnFire + '"'), 'light blue heart maps to heart on fire');
  assert.ok(emoji.includes('0x1F90E, "' + heartOnFire + '"'), 'brown heart maps to heart on fire');
});

test('the row name goes through StatusName.Choose so the masked number loses', () => {
  const dataService = source('WhatsappApp/Services/DataService.cs');
  // The protobuf history censors the push name to +39...85. NameFor must
  // resolve it through StatusName.Choose so the full number wins.
  const nameFor = dataService.indexOf('private string NameFor');
  const chooseInNameFor = dataService.indexOf('StatusName.Choose', nameFor);
  assert.ok(nameFor > 0 && chooseInNameFor > 0, 'NameFor calls StatusName.Choose');
});