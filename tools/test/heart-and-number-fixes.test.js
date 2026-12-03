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

test('the live message name path uses the resolved address, not the masked one', () => {
  const dataService = source('WhatsappApp/Services/DataService.cs');
  // The masked number from the protobuf history is `+39∙∙∙∙∙∙∙∙85`; the
  // resolved one is `+393892672185`. The contact name must go through
  // StatusName.Choose so the complete number wins when both are addresses.
  assert.match(dataService, /StatusName\.Choose\(\s*DisplayNameForJid\(message\.ChatId\), message\.SenderName\)/);
});

test('the heart emoji mapping sends every heart to the red one', () => {
  const emoji = source('WhatsappApp/Protocol/Client/EmojiText.cs');
  // The user's contact name has a heart that WP8.1 must draw as the red
  // heart (U+2764 U+FE0F), not as a blue or light blue one.
  const bs = String.fromCharCode(0x5c);
  assert.ok(emoji.includes('0x1F499, "' + bs + 'u2764' + bs + 'uFE0F"'), 'blue heart maps to red');
  assert.ok(emoji.includes('0x1FA75, "' + bs + 'u2764' + bs + 'uFE0F"'), 'light blue heart maps to red');
  assert.ok(emoji.includes('0x1F90E, "' + bs + 'u2764' + bs + 'uFE0F"'), 'brown heart maps to red');
});