// Smoke test: node test.js  (starts server on a random port, exercises the room protocol)
const assert = require('assert');
process.env.PORT = 18080 + Math.floor(Math.random() * 1000);
require('./server.js');
const WebSocket = require('ws');

function client() {
    return new Promise((res) => {
        const ws = new WebSocket(`ws://localhost:${process.env.PORT}/`);
        ws.q = []; ws.waiters = [];
        ws.on('message', (d) => { const m = JSON.parse(d); const w = ws.waiters.findIndex(f => f(m)); if (w >= 0) ws.waiters.splice(w, 1); else ws.q.push(m); });
        ws.next = (pred) => new Promise((r, j) => {
            const i = ws.q.findIndex(pred); if (i >= 0) return r(ws.q.splice(i, 1)[0]);
            const t = setTimeout(() => j(new Error('timeout')), 2000);
            ws.waiters.push((m) => { if (pred(m)) { clearTimeout(t); r(m); return true; } return false; });
        });
        ws.tx = (o) => ws.send(JSON.stringify(o));
        ws.on('open', () => res(ws));
    });
}

(async () => {
    const h = await client(), g = await client();
    h.tx({ type: 'create_room' });
    const created = await h.next(m => m.type === 'room_created');
    assert.match(created.code, /^[A-Z2-9]{5}$/);

    h.tx({ type: 'set_state', url: 'https://example.com/a.mp4', isPlaying: true, currentTime: 12 });
    await h.next(m => m.reason === 'load');

    g.tx({ type: 'join_room', code: created.code.toLowerCase() });
    await g.next(m => m.type === 'room_joined');
    const s = await g.next(m => m.type === 'sync_state' && m.reason === 'join');
    assert.strictEqual(s.url, 'https://example.com/a.mp4'); assert.strictEqual(s.currentTime, 12); assert.strictEqual(s.role, 'guest');

    g.tx({ type: 'set_state', isPlaying: false });
    await g.next(m => m.type === 'error');                       // guest cannot mutate
    g.tx({ type: 'queue_add', url: 'https://example.com/b.mp4' });   // guests may queue by default
    const q = await g.next(m => m.reason === 'queue'); assert.deepStrictEqual(q.queue, ['https://example.com/b.mp4']);
    g.tx({ type: 'queue_add', url: 'https://x.com/a" --exec "calc' });   // argument-injection attempt
    await g.next(m => m.type === 'error');
    h.tx({ type: 'set_options', allowGuestQueue: false });
    await g.next(m => m.reason === 'options');
    g.tx({ type: 'queue_add', url: 'https://example.com/c.mp4' });
    await g.next(m => m.type === 'error');                       // host disabled guest queue
    h.tx({ type: 'queue_skip' });
    const sk = await g.next(m => m.reason === 'load' && m.url.endsWith('b.mp4')); assert.strictEqual(sk.queue.length, 0);

    h.close();                                                    // host leaves -> guest promoted
    const p = await g.next(m => m.reason === 'host_changed'); assert.strictEqual(p.role, 'host');
    g.tx({ type: 'join_room', code: 'ZZZZZ' });
    await g.next(m => m.type === 'error');
    console.log('OK'); process.exit(0);
})().catch(e => { console.error('FAIL', e); process.exit(1); });
