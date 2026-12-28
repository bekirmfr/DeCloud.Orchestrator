(function () {
    'use strict';

    // Mirrors AbuseTriage.Map (Decision 6 — deterministic; no model in the loop).
    // Index = AbuseCategory enum value. Keep in step with the server.
    var TRIAGE = [
        { p: 'P0', t: 'A person reviews this within 2 hours.' },
        { p: 'P1', t: 'A person reviews this within 4 hours.' },
        { p: 'P1', t: 'A person reviews this within 8 hours.' },
        { p: 'P2', t: 'A person reviews this within 48 hours.' },
        { p: 'P3', t: 'A person reviews this within 72 hours.' },
        { p: 'P4', t: 'We review these as time allows.' }
    ];

    var $ = function (id) { return document.getElementById(id); };
    var form = $('form'), err = $('err'), submit = $('submit');

    // Prefill so "Report this" links can point here later:  /report.html?resource=vm:abc123
    try {
        var pre = new URLSearchParams(location.search).get('resource');
        if (pre) $('resource').value = pre.slice(0, 500);
    } catch (e) { /* no URLSearchParams — the form still works */ }

    $('description').addEventListener('input', function () {
        var n = this.value.length, c = $('count');
        c.textContent = n + ' / 2000';
        c.classList.toggle('over', n >= 2000);
    });

    $('category').addEventListener('change', function () {
        var v = this.value, tri = TRIAGE[+v];
        if (tri) {
            $('sla-pri').textContent = tri.p;
            $('sla-pri').setAttribute('data-p', tri.p);
            $('sla-text').textContent = tri.t;
            $('sla').classList.add('show');
        }
        $('note-csam').classList.toggle('show', v === '0');
        $('note-dmca').classList.toggle('show', v === '3');
    });

    function fail(msg) {
        err.textContent = msg;
        err.classList.add('show');
        err.scrollIntoView({ block: 'center' });
    }

    form.addEventListener('submit', async function (e) {
        e.preventDefault();
        err.classList.remove('show');

        var category = $('category').value;
        var resource = $('resource').value.trim();
        var description = $('description').value.trim();
        var wallet = $('wallet').value.trim();
        var contact = $('contact').value.trim();

        if (category === '') return fail('Choose what kind of problem it is.');
        if (!resource) return fail('Tell us what you are reporting — an ID, a name, or a link.');
        if (!description) return fail('Describe what is wrong with it.');
        if (wallet && !/^0x[a-fA-F0-9]{40}$/.test(wallet))
            return fail('That wallet address is not valid. It should be 0x followed by 40 characters — or leave it blank.');

        var body = { category: +category, reportedResource: resource, description: description };
        if (wallet) body.targetWallet = wallet;
        if (contact) body.reporterContact = contact;

        submit.disabled = true;
        submit.textContent = 'Sending…';

        try {
            var res = await fetch('/api/abuse', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(body)
            });

            var json = {};
            try { json = await res.json(); } catch (_) { /* empty or non-JSON body */ }
            var data = json.data || json;

            if (res.status === 429)
                return fail('Too many reports from your connection just now. Wait a minute and try again — nothing was lost, your text is still here.');
            if (res.status === 400)
                return fail((data.error && data.error.message) || 'Something in the form was not accepted. Check the fields and try again.');
            if (!res.ok || json.success === false)
                return fail('We could not save your report, so it has not been recorded. Please try again in a moment.');

            $('done-ref').textContent = data.reference || '(no reference returned)';
            $('done-sla').textContent = data.sla
                ? ('A person reviews reports like this within ' + data.sla + '.')
                : 'A person will review it.';
            form.style.display = 'none';
            $('done').classList.add('show');
            window.scrollTo(0, 0);
        } catch (_) {
            // Network-level failure: the request never landed, so nothing was recorded.
            // Say that plainly — a report someone believes was filed but wasn't is worse
            // than an obvious error.
            fail('Could not reach DeCloud. Your report has not been sent — check your connection and try again.');
        } finally {
            submit.disabled = false;
            submit.textContent = 'Send report';
        }
    });

    $('again').addEventListener('click', function () {
        form.reset();
        $('count').textContent = '0 / 2000';
        $('sla').classList.remove('show');
        $('note-csam').classList.remove('show');
        $('note-dmca').classList.remove('show');
        $('done').classList.remove('show');
        form.style.display = '';
        window.scrollTo(0, 0);
    });
})();
