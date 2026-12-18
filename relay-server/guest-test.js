// Joins a Watch Together room as a fake guest, so hosting can be tested without a second player.
//
//   node guest-test.js <ws-url> <ROOMCODE>
//
// Examples:
//   node guest-test.js ws://127.0.0.1:9835 AB3CD              (Direct / VPN hosting, same PC)
//   node guest-test.js wss://quick-brown-fox-jump.trycloudflare.com AB3CD   (Tunnel hosting)
//
// Prints every message the host room sends. Play, pause or seek a video in the game and the
// sync_state lines should change. Press Ctrl+C to leave.

const WebSocket = require('ws');

const [url, code] = process.argv.slice(2);
if (!url || !code) {
    console.log('usage: node guest-test.js <ws-url> <ROOMCODE>');
    process.exit(1);
}

const ws = new WebSocket(url);
let timer;

ws.on('open', () => {
    console.log('connected to', url);
    ws.send(JSON.stringify({ type: 'join_room', code: code.toUpperCase() }));
    timer = setInterval(() => ws.send(JSON.stringify({ type: 'ping' })), 4000);
});

ws.on('message', (data) => {
    let m;
    try { m = JSON.parse(data.toString()); } catch { console.log('non-JSON message'); return; }
    if (m.type === 'sync_state') {
        console.log(`sync_state [${m.reason}] playing=${m.isPlaying} time=${Number(m.currentTime).toFixed(1)}s ` +
                    `url=${m.url || '(none)'}`);
        if (m.screen) console.log(`  screen: place=${m.screen.loc} center=${m.screen.cx.toFixed(3)}, ${m.screen.cy.toFixed(3)}, ${m.screen.cz.toFixed(3)} yaw=${m.screen.yaw.toFixed(1)} size=${m.screen.w.toFixed(2)}x${m.screen.h.toFixed(2)}`);
        else console.log('  screen: (the host has not sent one)');
    } else if (m.type !== 'pong') {
        console.log(m.type, JSON.stringify(m));
    }
});

ws.on('error', (e) => console.log('error:', e.message));
ws.on('close', () => { clearInterval(timer); console.log('disconnected'); process.exit(0); });
