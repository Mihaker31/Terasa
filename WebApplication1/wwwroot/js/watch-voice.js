// @ts-nocheck
// Terasa Watch Together — Real-Time WebRTC Voice Chat Module


function showVoiceBanner(kind, title, detail, actionsHtml = '') {
    const box = document.getElementById('voice-err-banner');
    if (!box) return;
    box.className = 'voice-alert-banner ' + (kind || 'warn');
    box.style.display = 'flex';
    box.innerHTML = `
        <div style="flex:1;min-width:200px;">
            <strong style="display:block;font-size:12.5px;margin-bottom:2px;">${escapeHtml(title)}</strong>
            <span style="font-size:12px;opacity:0.9;">${escapeHtml(detail)}</span>
        </div>
        <div style="display:flex;gap:6px;align-items:center;flex-wrap:wrap;">
            ${actionsHtml}
            <button type="button" class="d-btn-outline" style="padding:3px 8px;font-size:11.5px;" onclick="clearVoiceBanner()" title="Сховати">✕</button>
        </div>`;
}

function clearVoiceBanner() {
    const box = document.getElementById('voice-err-banner');
    if (box) { box.style.display = 'none'; box.innerHTML = ''; }
}

function updateVoiceButtons() {
    const bar = document.getElementById('voice-bar');
    const jBtn = document.getElementById('btn-voice-join');
    const lBtn = document.getElementById('btn-voice-listen');
    const mBtn = document.getElementById('btn-voice-mute');
    const dBtn = document.getElementById('btn-voice-deafen');

    bar.classList.toggle('active', inVoice);
    const rBtn = document.getElementById('btn-voice-reconn');
    const pPill = document.getElementById('voice-ping-pill');
    const lang = getTerasaSettings().watchLang === 'en' ? 'en' : 'uk';
    if (inVoice) {
        jBtn.textContent = WT_I18N[lang].voice_leave;
        jBtn.className = 'd-btn-accent';
        if (lBtn) lBtn.style.display = 'none';
        mBtn.style.display = localStream ? 'inline-block' : 'none';
        dBtn.style.display = 'inline-block';
        if (rBtn) rBtn.style.display = 'inline-block';
        const dkBtn = document.getElementById('btn-voice-duck');
        if (dkBtn) {
            dkBtn.style.display = 'inline-block';
            dkBtn.textContent = autoDuckEnabled ? '🔉 Авто-приглуш.: Увімк.' : '🔊 Авто-приглуш.: Вимк.';
            dkBtn.style.borderColor = autoDuckEnabled ? '#22c55e' : '#353540';
        }
        if (pPill) pPill.style.display = 'inline-block';
        mBtn.textContent = voiceMuted ? '🔇 Мікрофон вимк.' : '🎙 Мікрофон увімк.';
        mBtn.style.borderColor = voiceMuted ? '#ef4444' : '#22c55e';
        dBtn.textContent = voiceDeafened ? '🔕 Звук вимк.' : '🔊 Звук увімк.';
        dBtn.style.borderColor = voiceDeafened ? '#ef4444' : '#353540';
    } else {
        jBtn.textContent = WT_I18N[lang].voice_join;
        jBtn.className = 'd-btn-green';
        if (lBtn) { lBtn.style.display = 'inline-block'; lBtn.textContent = WT_I18N[lang].voice_listen; }
        mBtn.style.display = 'none';
        dBtn.style.display = 'none';
        if (rBtn) rBtn.style.display = 'none';
        const dkBtn = document.getElementById('btn-voice-duck');
        if (dkBtn) dkBtn.style.display = 'none';
        if (pPill) pPill.style.display = 'none';
    }
}

async function toggleVoiceChat(listenOnly = false) {
    if (inVoice) {
        await leaveVoiceChat(true);
        return;
    }
    if (!conn || !currentRoom) return;
    ensureVoiceAudioCtx();

    clearVoiceBanner();
    if (!listenOnly) {
        if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
            showVoiceBanner(
                'error',
                '🎙 Мікрофон недоступний у цьому браузері',
                'Голосовий вхід потребує захищеного HTTPS-з’єднання. Перегляд відео працює без обмежень.',
                '<button type="button" class="d-btn-green" style="padding:4px 10px;font-size:11.5px;" onclick="toggleVoiceChat(true)">🎧 Увійти як слухач</button>'
            );
            return;
        }
        const uSet = getTerasaSettings();
        const audioConstraints = {
            echoCancellation: true,
            noiseSuppression: true,
            autoGainControl: true,
            channelCount: 1,
            sampleRate: 48000,
            latency: 0
        };
        if (uSet.preferredMicId) audioConstraints.deviceId = { ideal: uSet.preferredMicId };
        try {
            localStream = await navigator.mediaDevices.getUserMedia({ audio: audioConstraints, video: false });
        } catch (err1) {
            if (err1?.name === 'OverconstrainedError' || err1?.name === 'ConstraintNotSatisfiedError') {
                try {
                    localStream = await navigator.mediaDevices.getUserMedia({ audio: true, video: false });
                } catch (err2) {
                    return handleMicError(err2);
                }
            } else {
                return handleMicError(err1);
            }
        }
    } else {
        localStream = null;
    }

    const startMuted = listenOnly || !!getTerasaSettings().joinVoiceMuted;
    inVoice = true;
    voiceMuted = startMuted;
    voiceDeafened = false;
    if (localStream) {
        localStream.getAudioTracks().forEach(t => t.enabled = !startMuted);
    }
    setupLocalVoiceMeter(localStream);
    startVoiceStatsMonitor();
    updateVoiceButtons();
    await conn.invoke('JoinVoice', currentRoom.code).catch(() => {});
    if (startMuted && !listenOnly) await conn.invoke('SetVoiceMute', currentRoom.code, true).catch(() => {});
    if (listenOnly) {
        await conn.invoke('SetVoiceMute', currentRoom.code, true).catch(() => {});
        showToast('Ви увійшли в голос як слухач', 'success');
    } else {
        showToast('Ви підключилися до голосового чату', 'success');
    }
}

function handleMicError(err) {
    const name = err?.name || 'Error';
    const listenBtn = '<button type="button" class="d-btn-green" style="padding:4px 10px;font-size:11.5px;" onclick="toggleVoiceChat(true)">🎧 Увійти як слухач</button>';
    const retryBtn = '<button type="button" class="d-btn-outline" style="padding:4px 10px;font-size:11.5px;" onclick="toggleVoiceChat(false)">↻ Спробувати знову</button>';

    if (name === 'NotFoundError' || name === 'DevicesNotFoundError') {
        showVoiceBanner(
            'warn',
            '🎙 Мікрофон не знайдено на пристрої',
            'Підключіть гарнітуру або увійдіть у режимі «Тільки слухати». Відео продовжує працювати.',
            listenBtn
        );
    } else if (name === 'NotReadableError' || name === 'TrackStartError') {
        showVoiceBanner(
            'warn',
            '🎙 Мікрофон зайнятий іншою програмою',
            'Закрийте Discord, Zoom або інший додаток, який використовує мікрофон, і натисніть «Спробувати знову».',
            retryBtn + listenBtn
        );
    } else if (name === 'NotAllowedError' || name === 'PermissionDeniedError') {
        showVoiceBanner(
            'error',
            '🔒 Доступ до мікрофона заборонено браузером',
            'Натисніть іконку замка біля адреси сайту → дозвольте Мікрофон → спробуйте знову. Ви все одно можете дивитися відео або слухати друзів.',
            retryBtn + listenBtn
        );
    } else {
        showVoiceBanner(
            'error',
            `🎙 Не вдалося увімкнути мікрофон (${name})`,
            (err?.message || 'Перевірте налаштування звуку на пристрої.') + ' Перегляд відео працює нормально.',
            retryBtn + listenBtn
        );
    }
}

async function leaveVoiceChat(notifyServer = true) {
    const wasInVoice = inVoice;
    inVoice = false;
    voiceMuted = false;
    voiceDeafened = false;
    window._localSpeaking = false;

    if (voiceMeterTimer) { clearInterval(voiceMeterTimer); voiceMeterTimer = null; }
    if (voiceStatsTimer) { clearInterval(voiceStatsTimer); voiceStatsTimer = null; }
    restoreDuckingImmediate();
    localAnalyser = null;
    if (voiceAudioCtx) { try { voiceAudioCtx.close(); } catch { } voiceAudioCtx = null; }

    Object.keys(voicePeers).forEach(closeVoicePeer);
    if (localStream) {
        localStream.getTracks().forEach(t => t.stop());
        localStream = null;
    }

    clearVoiceBanner();
    updateVoiceButtons();
    if (notifyServer && wasInVoice && conn && currentRoom) {
        await conn.invoke('LeaveVoice', currentRoom.code).catch(() => {});
    }
    renderVoiceChips();
}

async function toggleVoiceMute() {
    if (!inVoice || !localStream) return;
    voiceMuted = !voiceMuted;
    localStream.getAudioTracks().forEach(t => t.enabled = !voiceMuted);
    updateVoiceButtons();
    if (conn && currentRoom) {
        await conn.invoke('SetVoiceMute', currentRoom.code, voiceMuted).catch(() => {});
    }
}

const peerVolumePrefs = {};

function getPeerVolume(peerId) {
    if (peerId in peerVolumePrefs) return peerVolumePrefs[peerId];
    if (voicePeers[peerId] && typeof voicePeers[peerId].volume === 'number') return voicePeers[peerId].volume;
    return 1.0;
}

function applyPeerVolumeOutput(peerState) {
    if (!peerState) return;
    const v = Math.max(0, Math.min(2, typeof peerState.volume === 'number' ? peerState.volume : 1));
    if (peerState.gainNode) {
        peerState.gainNode.gain.value = voiceDeafened ? 0 : v;
        if (peerState.audioEl) peerState.audioEl.muted = true; // audio routed through GainNode
    } else if (peerState.audioEl) {
        peerState.audioEl.muted = voiceDeafened;
        peerState.audioEl.volume = Math.min(1, v);
    }
}

function toggleVoiceDeafen() {
    if (!inVoice) return;
    voiceDeafened = !voiceDeafened;
    Object.values(voicePeers).forEach(p => applyPeerVolumeOutput(p));
    updateVoiceButtons();
}

function setPeerVolume(peerId, vol) {
    const clamped = Math.round(Math.max(0, Math.min(2, Number(vol) || 0)) * 100) / 100;
    peerVolumePrefs[peerId] = clamped;
    const p = voicePeers[peerId];
    if (p) {
        p.volume = clamped;
        applyPeerVolumeOutput(p);
    }
    const rng = document.getElementById(`pvol-rng-${peerId}`);
    if (rng && Math.abs(parseFloat(rng.value) - clamped) > 0.001) rng.value = String(clamped);
    const lbl = document.getElementById(`pvol-lbl-${peerId}`);
    if (lbl) {
        lbl.textContent = `${Math.round(clamped * 100)}%`;
        lbl.style.color = clamped > 1 ? '#fbbf24' : '#e4e4e7';
    }
}

function nudgePeerVolume(peerId, delta) {
    setPeerVolume(peerId, getPeerVolume(peerId) + delta);
}

function ensureVoiceAudioCtx() {
    if (!voiceAudioCtx) {
        const AC = window.AudioContext || window.webkitAudioContext;
        if (AC) voiceAudioCtx = new AC();
    }
    if (voiceAudioCtx && voiceAudioCtx.state === 'suspended') {
        voiceAudioCtx.resume().catch(() => {});
    }
    return voiceAudioCtx;
}

function createStreamAnalyser(stream) {
    try {
        const ctx = ensureVoiceAudioCtx();
        if (!ctx) return null;
        const src = ctx.createMediaStreamSource(stream);
        const analyser = ctx.createAnalyser();
        analyser.fftSize = 256;
        src.connect(analyser);
        return analyser;
    } catch { return null; }
}

function setupLocalVoiceMeter(stream) {
    localAnalyser = stream ? createStreamAnalyser(stream) : null;
    const buf = new Uint8Array(128);
    if (voiceMeterTimer) clearInterval(voiceMeterTimer);
    voiceMeterTimer = setInterval(() => {
        if (!inVoice) return;
        const checkLevel = (an) => {
            if (!an) return false;
            an.getByteFrequencyData(buf);
            let sum = 0;
            for (let i = 0; i < 40; i++) sum += buf[i];
            return (sum / 40) > 16;
        };
        const localNow = !voiceMuted && checkLevel(localAnalyser);
        window._localSpeaking = localNow;
        const myEl = document.querySelector(`.voice-chip[data-vconn="${conn?.connectionId}"]`);
        if (myEl) myEl.classList.toggle('speaking', localNow);

        let anySpeaking = localNow;
        for (const [pid, peer] of Object.entries(voicePeers)) {
            const sp = checkLevel(peer.analyser);
            if (sp) anySpeaking = true;
            if (peer.speaking !== sp) {
                peer.speaking = sp;
                const el = document.querySelector(`.voice-chip[data-vconn="${pid}"]`);
                if (el) el.classList.toggle('speaking', sp);
            }
        }
        updateAutoDucking(anySpeaking);
    }, 140);
}

async function createVoicePeerConnection(peerConnId, isInitiator) {
    if (!inVoice || !peerConnId) return null;
    if (voicePeers[peerConnId]) return voicePeers[peerConnId];

    const pc = new RTCPeerConnection(VOICE_ICE_CONFIG);
    const peerState = { pc, audioEl: null, volume: 1, iceQueue: [], analyser: null, speaking: false };
    voicePeers[peerConnId] = peerState;

    if (localStream) {
        localStream.getTracks().forEach(track => pc.addTrack(track, localStream));
    } else if (typeof pc.addTransceiver === 'function') {
        pc.addTransceiver('audio', { direction: 'recvonly' });
    }

    pc.onicecandidate = (ev) => {
        if (ev.candidate && conn && currentRoom) {
            conn.invoke('SendVoiceSignal', currentRoom.code, peerConnId, 'ice', JSON.stringify(ev.candidate)).catch(() => {});
        }
    };

    pc.ontrack = (ev) => {
        // Force zero jitter-buffer accumulation for real-time voice
        try {
            if (ev.receiver) {
                if ('playoutDelayHint' in ev.receiver) ev.receiver.playoutDelayHint = 0;
                if ('jitterBufferTarget' in ev.receiver) ev.receiver.jitterBufferTarget = 0;
            }
        } catch { }

        const remoteStream = ev.streams[0] || new MediaStream([ev.track]);
        let audio = peerState.audioEl;
        if (!audio) {
            audio = document.createElement('audio');
            audio.autoplay = true;
            audio.playsInline = true;
            audio.volume = peerState.volume;
            audio.muted = voiceDeafened;
            document.getElementById('voice-audio-sink').appendChild(audio);
            peerState.audioEl = audio;
        }
        if (audio.srcObject !== remoteStream) {
            audio.srcObject = remoteStream;
        }
        peerState.volume = getPeerVolume(peerConnId);
        // Route remote stream through Web Audio GainNode to support 0%–200% volume boost
        try {
            const ctx = ensureVoiceAudioCtx();
            if (ctx && !peerState.gainNode) {
                const src = ctx.createMediaStreamSource(remoteStream);
                const gain = ctx.createGain();
                gain.gain.value = voiceDeafened ? 0 : peerState.volume;
                src.connect(gain);
                gain.connect(ctx.destination);
                peerState.audioSrc = src;
                peerState.gainNode = gain;
            }
        } catch { }
        applyPeerVolumeOutput(peerState);
        audio.play().catch(() => {});
        peerState.analyser = createStreamAnalyser(remoteStream);
        renderParticipants(roomParticipants);
    };

    const getPeerName = () => {
        const p = (typeof roomParticipants !== 'undefined' ? roomParticipants : []).find(x => x.connectionId === peerConnId);
        return p?.username || 'учасником';
    };

    pc.oniceconnectionstatechange = () => {
        const st = pc.iceConnectionState;
        if (st === 'connected' || st === 'completed') {
            if (peerState.disconnectTimer) { clearTimeout(peerState.disconnectTimer); peerState.disconnectTimer = null; }
            clearVoiceBanner();
        } else if (st === 'disconnected') {
            if (peerState.disconnectTimer) clearTimeout(peerState.disconnectTimer);
            showVoiceBanner(
                'warn',
                `⚠️ Нестабільний голосовий зв’язок із ${getPeerName()}`,
                'Намагаємося відновити WebRTC-з’єднання автоматично...',
                '<button type="button" class="d-btn-outline" style="padding:4px 10px;font-size:11.5px;" onclick="reconnectVoice()">↻ Перепідключити</button>'
            );
            peerState.disconnectTimer = setTimeout(() => {
                if (pc.iceConnectionState === 'disconnected' || pc.iceConnectionState === 'failed') {
                    showVoiceBanner(
                        'error',
                        `❌ Голосовий канал із ${getPeerName()} не з’єднався (ICE)`,
                        'Ймовірно, мережа або VPN блокує пряме P2P-з’єднання. Спробуйте перепідключити голос або перевірте TURN-сервер.',
                        '<button type="button" class="d-btn-accent" style="padding:4px 10px;font-size:11.5px;" onclick="reconnectVoice()">↻ Перепідключити голос</button>'
                    );
                }
            }, 5000);
        } else if (st === 'failed') {
            showVoiceBanner(
                'error',
                `❌ Помилка голосового з’єднання (ICE) із ${getPeerName()}`,
                'Пряме WebRTC-з’єднання не вдалося (NAT/VPN). Відео продовжує працювати — спробуйте перепідключити голос.',
                '<button type="button" class="d-btn-accent" style="padding:4px 10px;font-size:11.5px;" onclick="reconnectVoice()">↻ Перепідключити голос</button>'
            );
            closeVoicePeer(peerConnId);
        }
    };

    pc.onconnectionstatechange = () => {
        if (pc.connectionState === 'failed') {
            showVoiceBanner(
                'error',
                `❌ Учасник ${getPeerName()} відключився від голосу`,
                'Спробуйте перепідключити голос, якщо проблема повторюється.',
                '<button type="button" class="d-btn-outline" style="padding:4px 10px;font-size:11.5px;" onclick="reconnectVoice()">↻ Перепідключити</button>'
            );
            closeVoicePeer(peerConnId);
        } else if (pc.connectionState === 'closed') {
            closeVoicePeer(peerConnId);
        }
    };

    if (isInitiator) {
        const offer = await pc.createOffer();
        offer.sdp = tuneOpusLowLatency(offer.sdp);
        await pc.setLocalDescription(offer);
        await conn.invoke('SendVoiceSignal', currentRoom.code, peerConnId, 'offer', JSON.stringify(offer)).catch(() => {});
    }

    return peerState;
}

async function handleVoiceSignal(sig) {
    if (!inVoice || !sig?.fromConnectionId) return;
    const fromId = sig.fromConnectionId;
    try {
        if (sig.signalType === 'offer') {
            const peer = await createVoicePeerConnection(fromId, false);
            if (!peer) return;
            await peer.pc.setRemoteDescription(new RTCSessionDescription(JSON.parse(sig.payload)));
            const answer = await peer.pc.createAnswer();
            answer.sdp = tuneOpusLowLatency(answer.sdp);
            await peer.pc.setLocalDescription(answer);
            await conn.invoke('SendVoiceSignal', currentRoom.code, fromId, 'answer', JSON.stringify(answer)).catch(() => {});
            await flushIceQueue(peer);
        } else if (sig.signalType === 'answer') {
            const peer = voicePeers[fromId];
            if (!peer) return;
            await peer.pc.setRemoteDescription(new RTCSessionDescription(JSON.parse(sig.payload)));
            await flushIceQueue(peer);
        } else if (sig.signalType === 'ice') {
            const peer = voicePeers[fromId];
            if (!peer) return;
            const cand = new RTCIceCandidate(JSON.parse(sig.payload));
            if (peer.pc.remoteDescription && peer.pc.remoteDescription.type) {
                await peer.pc.addIceCandidate(cand);
            } else {
                peer.iceQueue.push(cand);
            }
        }
    } catch { }
}

async function flushIceQueue(peer) {
    while (peer.iceQueue.length) {
        const c = peer.iceQueue.shift();
        try { await peer.pc.addIceCandidate(c); } catch { }
    }
}


async function reconnectVoice() {
    const wasListen = !localStream;
    showToast('Перепідключення голосового чату...', 'info');
    await leaveVoiceChat(true);
    setTimeout(() => toggleVoiceChat(wasListen), 250);
}

function startVoiceStatsMonitor() {
    if (voiceStatsTimer) clearInterval(voiceStatsTimer);
    voiceStatsTimer = setInterval(async () => {
        const pill = document.getElementById('voice-ping-pill');
        if (!pill || !inVoice) return;
        const peers = Object.values(voicePeers);
        if (!peers.length) {
            pill.className = 'ping-pill';
            pill.textContent = 'P2P · очікування';
            return;
        }
        let bestMs = null, relay = false;
        for (const p of peers) {
            try {
                const stats = await p.pc.getStats();
                stats.forEach(rep => {
                    if (rep.type === 'candidate-pair' && rep.state === 'succeeded' && typeof rep.currentRoundTripTime === 'number') {
                        const ms = Math.round(rep.currentRoundTripTime * 1000);
                        if (bestMs === null || ms < bestMs) bestMs = ms;
                    }
                    if (rep.type === 'local-candidate' && rep.candidateType === 'relay') relay = true;
                });
            } catch { }
        }
        if (bestMs === null) {
            pill.className = 'ping-pill warn';
            pill.textContent = 'ICE · з’єднання...';
        } else {
            pill.className = 'ping-pill' + (bestMs > 250 ? ' bad' : bestMs > 120 ? ' warn' : '');
            pill.textContent = `${relay ? 'TURN' : 'P2P'} · ${bestMs} ms`;
        }
    }, 2500);
}

function closeVoicePeer(peerConnId) {
    const peer = voicePeers[peerConnId];
    if (!peer) return;
    if (peer.disconnectTimer) { clearTimeout(peer.disconnectTimer); peer.disconnectTimer = null; }
    try { peer.pc.close(); } catch { }
    if (peer.audioSrc) { try { peer.audioSrc.disconnect(); } catch { } }
    if (peer.gainNode) { try { peer.gainNode.disconnect(); } catch { } }
    if (peer.audioEl) {
        peer.audioEl.srcObject = null;
        peer.audioEl.remove();
    }
    delete voicePeers[peerConnId];
    renderVoiceChips();
}
