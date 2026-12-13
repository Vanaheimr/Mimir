// How sizes and ages are shown - src/format.ts, checked without a browser.
// Node strips the types of the imported .ts file itself (Node 22.18+).
//
//   npm test

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';

import { formatAge, formatBytes } from '../src/format.ts';


describe('formatBytes', () => {

    it('shows bytes below one KiB as they are', () => {
        assert.equal(formatBytes(0),    '0 B');
        assert.equal(formatBytes(1),    '1 B');
        assert.equal(formatBytes(1023), '1023 B');
    });

    it('uses binary units with one decimal from KiB up', () => {
        assert.equal(formatBytes(1024),              '1.0 KiB');
        assert.equal(formatBytes(1536),              '1.5 KiB');
        assert.equal(formatBytes(12.3 * 1024 ** 2),  '12.3 MiB');
        assert.equal(formatBytes(5 * 1024 ** 4),     '5.0 TiB');
    });

    it('stops at the largest unit', () => {
        assert.equal(formatBytes(2048 * 1024 ** 5), '2048.0 PiB');
    });

    it('says it does not know for what is no length', () => {
        assert.equal(formatBytes(-1),       '?');
        assert.equal(formatBytes(Number.NaN), '?');
        assert.equal(formatBytes(Infinity), '?');
    });

});


describe('formatAge', () => {

    const now = new Date('2026-12-13T12:00:00Z');
    const ago = seconds => new Date(now.getTime() - seconds * 1000);

    it('says "just now" for the last few seconds', () => {
        assert.equal(formatAge(ago(0),  now), 'just now');
        assert.equal(formatAge(ago(44), now), 'just now');
    });

    it('counts minutes, hours and days', () => {
        assert.equal(formatAge(ago(60),           now), '1 minute ago');
        assert.equal(formatAge(ago(5 * 60),       now), '5 minutes ago');
        assert.equal(formatAge(ago(3600),         now), '1 hour ago');
        assert.equal(formatAge(ago(3 * 3600),     now), '3 hours ago');
        assert.equal(formatAge(ago(24 * 3600),    now), 'yesterday');
        assert.equal(formatAge(ago(5 * 86400),    now), '5 days ago');
    });

    it('gives the date itself from a month on', () => {
        assert.equal(formatAge(new Date('2026-10-01T08:00:00Z'), now), '2026-10-01');
    });

});
