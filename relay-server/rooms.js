// Watch-Together room protocol (JSON over WebSocket).
// Mounted on every path except the legacy /host and /join/:code relay paths.
//
// Client -> server                         Server -> client
//   create_room                              room_created {code, clientId, role}
//   join_room {code}                         room_joined {code, clientId, role}, then sync_state
//   leave_room                               left_room
//   set_state {url?, isPlaying?, currentTime?}  (host)   sync_state (broadcast)
//   heartbeat {currentTime, isPlaying}       (host)      sync_state reason:"heartbeat"
//   queue_add {url}                          (host, or guest if allowGuestQueue)
//   queue_remove {index}                     (host)
//   queue_skip                               (host)
//   set_options {allowGuestQueue}            (host)
//   ping                                     pong
//   (any failure)                            error {message}
//
// sync_state = { type, reason, code, url, isPlaying, currentTime, updatedAt, serverNow,
//                queue, allowGuestQueue, hostId, members, role }
// Clients should compute: expected = currentTime + (serverNow - updatedAt)/1000 while playing.
// Using serverNow (not the client clock) avoids clock-skew errors.

const crypto = require('crypto');

const CODE_ALPHABET = 'ABCDEFGHJKLMNPQRSTUVWXYZ23456789'; // no 0/O/1/I
const CODE_LENGTH = 5;
const MAX_QUEUE = 100;
const MAX_MEMBERS = 50;
const MAX_URL_LENGTH = 2048;
const OPEN = 1;

const rooms = new Map();

function makeCode() {
    let code;
    do {
        code = '';
        const bytes = crypto.randomBytes(CODE_LENGTH);
        for (let i = 0; i < CODE_LENGTH; i++) code += CODE_ALPHABET[bytes[i] % CODE_ALPHABET.length];
    } while (rooms.has(code));
    return code;
}

function send(ws, obj) {
    if (ws.readyState === OPEN) ws.send(JSON.stringify(obj));
}

function validUrl(u) {
    if (typeof u !== 'string' || u.length === 0 || u.length > MAX_URL_LENGTH) return false;
    return /^https?:\/\/[^\s"'\\\x00-\x1f]+$/i.test(u);
}

function snapshot(room, reason, forClient) {
    return {
        type: 'sync_state',
        reason,
        code: room.code,
        url: room.url,
        isPlaying: room.isPlaying,
        currentTime: room.currentTime,
        updatedAt: room.updatedAt,
        serverNow: Date.now(),
        queue: room.queue,
        allowGuestQueue: room.allowGuestQueue,
        hostId: room.hostId,
        members: room.members.size,
        role: forClient ? (forClient.id === room.hostId ? 'host' : 'guest') : undefined,
        screen: room.screen || null,
    };
}

function broadcast(room, reason) {
    for (const c of room.members.values()) send(c.ws, snapshot(room, reason, c));
}

function removeMember(c) {
    const room = c.room;
    if (!room) return;
    c.room = null;
    room.members.delete(c.id);

    if (room.members.size === 0) {
        rooms.delete(room.code);
        console.log(`[rooms] ${room.code} closed (empty)`);
        return;
    }
    if (room.hostId === c.id) {
        // Promote the longest-connected remaining member (Map preserves insertion order).
        room.hostId = room.members.keys().next().value;
        console.log(`[rooms] ${room.code} host left, promoted ${room.hostId}`);
        broadcast(room, 'host_changed');
    } else {
        broadcast(room, 'member_left');
    }
}

function handleConnection(ws) {
    const c = { id: crypto.randomBytes(4).toString('hex'), ws, room: null, lastMsg: 0, tokens: 20 };

    ws.on('message', (data) => {
        // Token bucket: 20 burst, refilled at 10/s.
        const now = Date.now();
        c.tokens = Math.min(20, c.tokens + ((now - c.lastMsg) / 1000) * 10);
        c.lastMsg = now;
        if (c.tokens < 1) return;
        c.tokens -= 1;

        let msg;
        try { msg = JSON.parse(data.toString()); } catch { return send(ws, { type: 'error', message: 'Invalid JSON' }); }
        if (!msg || typeof msg.type !== 'string') return;
        try { dispatch(c, msg); } catch (e) { console.warn(`[rooms] ${e.message}`); }
    });
    ws.on('close', () => removeMember(c));
    ws.on('error', () => { /* close follows */ });
}

function dispatch(c, msg) {
    const room = c.room;
    const isHost = room && room.hostId === c.id;
    const fail = (message) => send(c.ws, { type: 'error', message });

    switch (msg.type) {
        case 'ping': return send(c.ws, { type: 'pong', serverNow: Date.now() });

        case 'create_room': {
            if (room) removeMember(c);
            const code = makeCode();
            const r = {
                code, hostId: c.id, members: new Map([[c.id, c]]),
                url: '', isPlaying: false, currentTime: 0, updatedAt: Date.now(),
                queue: [], allowGuestQueue: true,
            };
            rooms.set(code, r);
            c.room = r;
            console.log(`[rooms] ${code} created by ${c.id}`);
            send(c.ws, { type: 'room_created', code, clientId: c.id, role: 'host' });
            return send(c.ws, snapshot(r, 'created', c));
        }

        case 'join_room': {
            const code = String(msg.code || '').trim().toUpperCase();
            const r = rooms.get(code);
            if (!r) return fail('Room not found');
            if (r.members.size >= MAX_MEMBERS) return fail('Room is full');
            if (room) removeMember(c);
            r.members.set(c.id, c);
            c.room = r;
            send(c.ws, { type: 'room_joined', code, clientId: c.id, role: 'guest' });
            send(c.ws, snapshot(r, 'join', c));
            for (const m of r.members.values())
                if (m !== c) send(m.ws, snapshot(r, 'member_joined', m));
            return;
        }

        case 'leave_room':
            removeMember(c);
            return send(c.ws, { type: 'left_room' });
    }

    if (!room) return fail('Not in a room');

    switch (msg.type) {
        case 'set_state': {
            if (!isHost) return fail('Only the host can control playback');
            if (msg.url !== undefined) {
                if (msg.url !== '' && !validUrl(msg.url)) return fail('Invalid URL');
                room.url = msg.url;
            }
            if (typeof msg.isPlaying === 'boolean') room.isPlaying = msg.isPlaying;
            if (Number.isFinite(msg.currentTime)) room.currentTime = Math.max(0, msg.currentTime);
            room.updatedAt = Date.now();
            return broadcast(room, msg.url !== undefined ? 'load' : 'state');
        }

        case 'heartbeat': {
            if (!isHost) return;
            if (Number.isFinite(msg.currentTime)) room.currentTime = Math.max(0, msg.currentTime);
            if (typeof msg.isPlaying === 'boolean') room.isPlaying = msg.isPlaying;
            room.updatedAt = Date.now();
            return broadcast(room, 'heartbeat');
        }

        case 'queue_add': {
            if (!isHost && !room.allowGuestQueue) return fail('Guests cannot add to the queue');
            if (!validUrl(msg.url)) return fail('Invalid URL');
            if (room.queue.length >= MAX_QUEUE) return fail('Queue is full');
            if (!room.url) {
                // Nothing playing: the first video added by anyone starts immediately.
                room.url = msg.url; room.isPlaying = true; room.currentTime = 0;
                room.updatedAt = Date.now();
                return broadcast(room, 'load');
            }
            room.queue.push(msg.url);
            return broadcast(room, 'queue');
        }

        case 'queue_remove': {
            if (!isHost) return fail('Only the host can remove queue items');
            const i = Number(msg.index);
            if (!Number.isInteger(i) || i < 0 || i >= room.queue.length) return fail('Bad queue index');
            room.queue.splice(i, 1);
            return broadcast(room, 'queue');
        }

        case 'queue_skip': {
            if (!isHost) return fail('Only the host can skip');
            if (room.queue.length === 0) {
                room.url = ''; room.isPlaying = false; room.currentTime = 0;
            } else {
                room.url = room.queue.shift(); room.isPlaying = true; room.currentTime = 0;
            }
            room.updatedAt = Date.now();
            return broadcast(room, 'load');
        }

        case 'set_options': {
            if (!isHost) return fail('Only the host can change options');
            if (typeof msg.allowGuestQueue === 'boolean') room.allowGuestQueue = msg.allowGuestQueue;
            return broadcast(room, 'options');
        }

        case 'set_screen': {
            if (!isHost) return fail('Only the host can move the screen');
            const s = msg.screen;
            if (!s || typeof s !== 'object' || typeof s.loc !== 'string' || s.loc.length > 120) return fail('Invalid screen');
            const num = (v) => (typeof v === 'number' && Number.isFinite(v) ? v : 0);
            room.screen = {
                loc: s.loc,
                cx: num(s.cx), cy: num(s.cy), cz: num(s.cz),
                yaw: num(s.yaw), pitch: num(s.pitch), roll: num(s.roll),
                w: num(s.w), h: num(s.h), visible: s.visible !== false,
            };
            return broadcast(room, 'screen');
        }

        default:
            return fail(`Unknown message type: ${msg.type}`);
    }
}

module.exports = { handleConnection, roomCount: () => rooms.size };
