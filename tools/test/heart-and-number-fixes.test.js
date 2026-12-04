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
const redHeart = bs + 'u2764' + bs + 'uFE0F';
const heartOnFire = redHeart + bs + 'U0001F525';

test('the live message name path uses the resolved address, not the masked one', () => {
  const dataService = source('WhatsappApp/Services/DataService.cs');
  // The masked number from the protobuf history is `+39∙∙∙∙∙∙∙∙85`; the
  // resolved one is `+393892672185`. The contact name must go through
  // StatusName.Choose so the complete number wins when both are addresses.
  assert.match(dataService, /StatusName\.Choose\(\s*DisplayNameForJid\(message\.ChatId\), message\.SenderName\)/);
});

test('the heart emoji mapping sends every heart to one red heart', () => {
  const emoji = source('WhatsappApp/Protocol/Client/EmojiText.cs');
  // A heart on fire (❤️‍🔥) is one emoji to a person, but WP8.1 cannot draw the ZWJ
  // sequence as one glyph: it splits into heart plus fire, two separate emoji on the
  // row. So every heart becomes a single red heart - one glyph, nothing to split.
  assert.ok(emoji.includes('0x1F499, "' + redHeart + '"'), 'blue heart maps to one red heart');
  assert.ok(emoji.includes('0x1FA75, "' + redHeart + '"'), 'light blue heart maps to one red heart');
  assert.ok(emoji.includes('0x1F90E, "' + redHeart + '"'), 'brown heart maps to one red heart');
  // No mapping leaves the fire behind the heart: that is the two-glyph split the row showed.
  assert.ok(!emoji.includes('"' + heartOnFire + '"'), 'no heart maps to heart plus fire');
});

test('the row name goes through StatusName.Choose so the masked number loses', () => {
  const dataService = source('WhatsappApp/Services/DataService.cs');
  // The protobuf history censors the push name to +39...85. NameFor must
  // resolve it through StatusName.Choose so the full number wins.
  const nameFor = dataService.indexOf('private string NameFor');
  const chooseInNameFor = dataService.indexOf('StatusName.Choose', nameFor);
  assert.ok(nameFor > 0 && chooseInNameFor > 0, 'NameFor calls StatusName.Choose');
});