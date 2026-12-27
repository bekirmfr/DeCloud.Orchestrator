import assert from 'node:assert/strict';
import { test } from 'node:test';
import { readDeclaration } from '../src/nodeDeclaration.js';

const WALLET = '0x19E7E376E7C213B7E7e7e46cc70A5dD086DAff2A';

// Exactly what create_signing_message in the node agent's cli/cli-decloud-node writes.
const TEXT = `DeCloud Node Declaration

Country:    TR
Region:     eu-east
Machine ID: 0123456789abcdef0123456789abcdef
Wallet:     ${WALLET}
Terms of Service version: 1.0.0
Terms of Service hash: ${'ab'.repeat(32)}
Timestamp:  2026-12-27T18:40:00Z

This signature attests that the operator of this wallet declares
the above DeCloud node to be located in the stated country and
network region, and that the operator has read and accepts the
DeCloud Terms of Service identified above. The orchestrator will
use this declaration for jurisdictional placement of tenant
workloads.`;

const link = (text, wallet = WALLET) => '?' + new URLSearchParams({ message: btoa(text), wallet });

test('reads the declaration the node tool writes, unchanged', () => {
    const d = readDeclaration(link(TEXT));
    assert.equal(d.message, TEXT);
    assert.equal(d.machineId, '0123456789abcdef0123456789abcdef');
    assert.equal(d.wallet, WALLET);
    assert.equal(d.country, 'TR');
    assert.equal(d.region, 'eu-east');
});

test('refuses everything else', () => {
    const bad = {
        'a login text': 'decloud.stackfi.tech wants you to sign in with your Ethereum account',
        'text before': 'I owe you money.\n' + TEXT,
        'text after': TEXT + '\nI owe you money.',
        'a line break at the end': TEXT + '\n',
        'an extra line': TEXT.replace('Region:', 'Also: my SSH key\nRegion:'),
        'text inside a field': TEXT.replace('eu-east', 'eu-east and my SSH key'),
        'a missing line': TEXT.replace(/Terms of Service hash.*\n/, ''),
        'nothing': '',
    };
    for (const [name, text] of Object.entries(bad)) assert.equal(readDeclaration(link(text)), null, name);
    assert.equal(readDeclaration(''), null);
    assert.equal(readDeclaration('?message=%%%'), null);
});

test('refuses a declaration for another wallet than the link names', () => {
    assert.equal(readDeclaration(link(TEXT, '0x' + '1'.repeat(40))), null);
    assert.ok(readDeclaration(link(TEXT, WALLET.toLowerCase())));
});
