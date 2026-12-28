(function () {
    'use strict';
    var $ = function (id) { return document.getElementById(id); };

    function esc(s) {
        return String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;')
            .replace(/>/g, '&gt;').replace(/"/g, '&quot;');
    }

    // Small Markdown renderer — only what the terms document actually uses.
    // Escapes FIRST, then adds markup: the document is ours, but a terms page that
    // renders whatever the server sends is not somewhere to be relaxed about it.
    function md(src) {
        var lines = String(src).replace(/\r\n/g, '\n').split('\n');
        var out = [], para = [], quote = [], list = [];

        function inline(t) {
            return esc(t)
                .replace(/`([^`]+)`/g, '<code>$1</code>')
                .replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>')
                .replace(/(^|[^*])\*([^*\n]+)\*/g, '$1<em>$2</em>')
                .replace(/\[([^\]]+)\]\(([^)\s]+)\)/g,
                    '<a href="$2" target="_blank" rel="noopener noreferrer">$1</a>');
        }
        function flushPara() { if (para.length) { out.push('<p>' + inline(para.join(' ')) + '</p>'); para = []; } }
        function flushQuote() {
            if (quote.length) {
                out.push('<blockquote>' + quote.join(' ').split(/ {2,}/).map(function (q) { return '<p>' + inline(q) + '</p>'; }).join('') + '</blockquote>');
                quote = [];
            }
        }
        function flushList() {
            if (list.length) {
                out.push('<ul>' + list.map(function (li) { return '<li>' + inline(li) + '</li>'; }).join('') + '</ul>');
                list = [];
            }
        }
        function flushAll() { flushPara(); flushQuote(); flushList(); }

        lines.forEach(function (raw) {
            var line = raw.replace(/\s+$/, '');

            if (/^>\s?/.test(line)) { flushPara(); flushList(); quote.push(line.replace(/^>\s?/, '')); return; }
            if (quote.length && line === '') { flushQuote(); return; }

            if (/^[-*]\s+/.test(line)) { flushPara(); flushQuote(); list.push(line.replace(/^[-*]\s+/, '')); return; }
            if (list.length && line === '') { flushList(); return; }

            if (/^---+$/.test(line)) { flushAll(); out.push('<hr>'); return; }
            var h = /^(#{1,3})\s+(.*)$/.exec(line);
            if (h) { flushAll(); out.push('<h' + h[1].length + '>' + inline(h[2]) + '</h' + h[1].length + '>'); return; }
            if (line === '') { flushAll(); return; }
            para.push(line);
        });

        flushAll();
        return out.join('\n');
    }

    async function sha256Hex(text) {
        if (!(window.crypto && crypto.subtle)) return null;   // needs a secure context
        var buf = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text));
        return Array.from(new Uint8Array(buf))
            .map(function (b) { return b.toString(16).padStart(2, '0'); }).join('');
    }

    (async function load() {
        var payload;
        try {
            var res = await fetch('/api/tos', { headers: { 'Accept': 'application/json' } });
            if (!res.ok) throw new Error('HTTP ' + res.status);
            payload = await res.json();
        } catch (e) {
            $('state').className = 'state err';
            $('state').textContent = 'Could not load the terms right now. Try again shortly, ' +
                'or read them as JSON at /api/tos.';
            return;
        }

        var d = payload.data || payload;
        var version = d.version || '', hash = (d.hash || '').toLowerCase(), text = d.text || '';

        if (!text.trim()) {
            // TosService fails closed on an empty document: no terms means no deploys.
            // Say what that means rather than showing a blank page.
            $('state').className = 'state err';
            $('state').textContent = 'The terms are not published right now. VM creation is ' +
                'blocked while that is true — this is a server-side problem, not yours.';
            return;
        }

        $('v-version').textContent = version || '(none)';
        $('v-hash').textContent = hash || '(none)';
        $('ident').style.display = '';
        $('state').style.display = 'none';
        $('doc').innerHTML = md(text);

        // Verify the server's hash against the bytes it just served us.
        var chk = $('v-check');
        var local = await sha256Hex(text);
        if (local === null) {
            chk.className = 'chk wait';
            chk.textContent = 'not checked here';
            chk.title = 'Hash verification needs a secure context (https).';
            return;
        }
        if (local === hash) {
            chk.className = 'chk ok';
            chk.textContent = '✓ verified in your browser';
            chk.title = 'Your browser hashed the text above and got the same value.';
        } else {
            chk.className = 'chk bad';
            chk.textContent = '✗ does not match';
            $('alarm').className = 'alarm show';
            $('alarm').innerHTML =
                '<strong>The hash does not match the text on this page.</strong> Your browser hashed ' +
                'what the server sent and got <code>' + esc(local.slice(0, 16)) + '…</code>, but the server ' +
                'says the version in force is <code>' + esc(hash.slice(0, 16)) + '…</code>. Signing an ' +
                'acceptance commits you to the hash, not to the words — so until this is fixed, do not ' +
                'assume the terms you signed are the terms above. Please report it.';
        }
    })();
})();
