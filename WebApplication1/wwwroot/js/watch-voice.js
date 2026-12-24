// @ts-nocheck

// Spatial Audio (Cinema Seating stereo pan via Web Audio StereoPannerNode)
let spatialVoiceEnabled = getTerasaSettings().spatialVoice !== false;

function getPeerSeatLabel(peerConnId) {
    if (!spatialVoiceEnabled) return '';
    const p = voicePeers[peerConnId];
    if (!p || typeof p.pan !== 'number') return '';
    if (p.pan <= -0.22) return '◀ Л';
    if (p.pan >= 0.22) return 'П ▶';
    return '● Ц';
}

function rebalanceSpatialPans() {
    const ids = Object.keys(voicePeers).sort();
    const n = ids.length;
    ids.forEach((id, idx) => {
        const peer = voicePeers[id];
        if (!peer) return;
        let panVal = 0;
        if (spatialVoiceEnabled && n > 0) {
            if (n === 1) panVal = 0;
            else if (n === 2) panVal = idx === 0 ? -0.55 : 0.55;
            else panVal = -0.78 + (1.56 * idx) / (n - 1);
        }
        peer.pan = panVal;
        if (peer.pannerNode && peer.pannerNode.pan) {
            try { peer.pannerNode.pan.value = panVal; } catch { }
        }
    });
    if (typeof renderVoiceChips === 'function') renderVoiceChips();
}

function toggleSpatialVoice() {
    spatialVoiceEnabled = !spatialVoiceEnabled;
    saveTerasaSettings({ spatialVoice: spatialVoiceEnabled });
    rebalanceSpatialPans();
    updateVoiceButtons();
    showToast(
        spatialVoiceEnabled
            ? '🎧 Просторовий голос увімкнено (голоси друзів розведено по панорамі)'
            : '🎧 Просторовий голос вимкнено (моно-центр)',
        'info'
    );
}

// Terasa Watch Together — Real-Time WebRTC Voice Chat Module

let voiceJoining = false;
let voiceReconnectTimer = null;
let localAnalyserSrc = null;
const peerVolumePrefs = {};
const pendingIceByPeer = {}; // Buffers early ICE candidates arriving before offer

function safeCssEscape(val) {
    const s = String(val || '');
    if (window.CSS && typeof window.CSS.escape === 'function') return window.CSS.escape(s);
    return s.replace(/([^\w-])/g, '\\$1');
}

function showVoiceBanner(kind, title, detail, actionsHtml = '') {
    const box = document.getElementById('voice-err-banner');
    if (!box) return;
    box.className = 'voice-alert-banner ' + (kind || 'warn');
    box.style.display = 'flex';
    box.innerHTML = `
        <div style="flex:1;min-width:200px;">
            <strong style="display:block;font-size:12.5px;margin-bottom:2px;">${escapeHtml(title)}</strong>
            <span style="font-size:12px;opacity:0.92;">${escapeHtml(detail)}</span>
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

function hasAnyUnhealthyPeer() {
    return Object.values(voicePeers).some(p => {
        const st = p?.pc?.iceConnectionState;
        return st === 'disconnected' || st === 'failed';
    });
}

function unlockVoicePlayback() {
    ensureVoiceAudioCtx();
    Object.values(voicePeers).forEach(p => {
        applyPeerVolumeOutput(p);
        if (p.audioEl) p.audioEl.play().catch(() => {});
    });
    clearVoiceBanner();
    showToast('Звук голосового чату активовано', 'success');
}

function updateVoiceButtons() {
    const bar = document.getElementById('voice-bar');
    const jBtn = document.getElementById('btn-voice-join');
    const lBtn = document.getElementById('btn-voice-listen');
    const mBtn = document.getElementById('btn-voice-mute');
    const dBtn = document.getElementById('btn-voice-deafen');
    const rBtn = document.getElementById('btn-voice-reconn');
    const dkBtn = document.getElementById('btn-voice-duck');
    const spBtn = document.getElementById('btn-voice-spatial');
    const pPill = document.getElementById('voice-ping-pill');

    const hasActiveRoom = !!(typeof currentRoom !== 'undefined' && currentRoom && typeof conn !== 'undefined' && conn && conn.state === 'Connected');

    if (!hasActiveRoom) {
        if (bar) bar.classList.remove('active');
        if (jBtn) {
            jBtn.disabled = true;
            jBtn.textContent = '🎙 Увійти в голос';
            jBtn.className = 'd-btn-outline';
        }
        if (lBtn) {
            lBtn.disabled = true;
            lBtn.style.display = 'inline-block';
            lBtn.textContent = '🎧 Тільки слухати';
        }
        if (mBtn) mBtn.style.display = 'none';
        if (dBtn) dBtn.style.display = 'none';
        if (rBtn) rBtn.style.display = 'none';
        if (dkBtn) dkBtn.style.display = 'none';
        if (spBtn) spBtn.style.display = 'none';
        if (pPill) pPill.style.display = 'none';
        return;
    }

    if (bar) bar.classList.toggle('active', inVoice);
    const lang = getTerasaSettings().watchLang === 'en' ? 'en' : 'uk';
    const dict = (typeof WT_I18N !== 'undefined' && WT_I18N[lang]) ? WT_I18N[lang] : {
        voice_join: '🎙 Увійти в голос',
        voice_listen: '🎧 Тільки слухати',
        voice_leave: 'Вийти з голосу'
    };

    if (jBtn) jBtn.disabled = voiceJoining;
    if (lBtn) lBtn.disabled = voiceJoining;

    if (inVoice) {
        if (jBtn) {
            jBtn.textContent = dict.voice_leave;
            jBtn.className = 'd-btn-accent';
        }
        if (lBtn) lBtn.style.display = 'none';
        if (mBtn) {
            mBtn.style.display = localStream ? 'inline-block' : 'none';
            mBtn.textContent = voiceMuted ? '🔇 Мікрофон вимк.' : '🎙 Мікрофон увімк.';
            mBtn.style.borderColor = voiceMuted ? '#ef4444' : '#22c55e';
            mBtn.setAttribute('aria-pressed', String(voiceMuted));
        }
        if (dBtn) {
            dBtn.style.display = 'inline-block';
            dBtn.textContent = voiceDeafened ? '🔕 Звук вимк.' : '🔊 Звук увімк.';
            dBtn.style.borderColor = voiceDeafened ? '#ef4444' : '#353540';
            dBtn.setAttribute('aria-pressed', String(voiceDeafened));
        }
        if (rBtn) rBtn.style.display = 'inline-block';
        if (dkBtn) {
            dkBtn.style.display = 'inline-block';
            dkBtn.textContent = autoDuckEnabled ? '🔉 Авто-приглуш.: Увімк.' : '🔊 Авто-приглуш.: Вимк.';
            dkBtn.style.borderColor = autoDuckEnabled ? '#22c55e' : '#353540';
            dkBtn.setAttribute('aria-pressed', String(autoDuckEnabled));
        }
        if (pPill) pPill.style.display = 'inline-block';
    } else {
        if (jBtn) {
            jBtn.textContent = voiceJoining ? '⏳ Підключення...' : dict.voice_join;
            jBtn.className = 'd-btn-green';
        }
        if (lBtn) {
            lBtn.style.display = 'inline-block';
            lBtn.textContent = dict.voice_listen;
        }
        if (mBtn) mBtn.style.display = 'none';
        if (dBtn) dBtn.style.display = 'none';
        if (rBtn) rBtn.style.display = 'none';
        if (dkBtn) dkBtn.style.display = 'none';
        if (pPill) pPill.style.display = 'none';
    }
}

async function toggleVoiceChat(listenOnly = false, forceMuted = null) {
    if (voiceJoining) return;
    if (inVoice) {
        await leaveVoiceChat(true);
        return;
    }
    if (!conn || !currentRoom || conn.state !== 'Connected') {
        showToast('Спочатку увійдіть у кімнату', 'warning');
        return;
    }

    voiceJoining = true;
    updateVoiceButtons();
    ensureVoiceAudioCtx();
    clearVoiceBanner();

    let acquiredStream = null;
    try {
        if (!listenOnly) {
            if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
                showVoiceBanner(
                    'error',
                    '🎙 Мікрофон недоступний у цьому браузері',
                    'WebRTC потребує захищеного HTTPS-з’єднання. Перегляд відео працює без обмежень.',
                    '<button type="button" class="d-btn-green" style="padding:4px 10px;font-size:11.5px;" onclick="toggleVoiceChat(true)">🎧 Увійти як слухач</button>'
                );
                showToast('Мікрофон недоступний у цьому браузері. Перегляд відео триває.', 'warning');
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
                acquiredStream = await navigator.mediaDevices.getUserMedia({ audio: audioConstraints, video: false });
            } catch (err1) {
                if (err1?.name === 'OverconstrainedError' || err1?.name === 'ConstraintNotSatisfiedError') {
                    try {
                        acquiredStream = await navigator.mediaDevices.getUserMedia({ audio: true, video: false });
                    } catch (err2) {
                        handleMicError(err2);
                        return;
                    }
                } else {
                    handleMicError(err1);
                    return;
                }
            }

            // Room may have been closed while user was answering the browser permission prompt
            if (!conn || !currentRoom) {
                acquiredStream.getTracks().forEach(t => t.stop());
                return;
            }

            // Detect hot-unplug of USB headset / microphone
            acquiredStream.getAudioTracks().forEach(track => {
                track.onended = () => {
                    if (!inVoice || localStream !== acquiredStream) return;
                    voiceMuted = true;
                    updateVoiceButtons();
                    if (conn && currentRoom) {
                        conn.invoke('SetVoiceMute', currentRoom.code, true).catch(() => {});
                    }
                    showVoiceBanner(
                        'warn',
                        '🎙 Мікрофон від’єднано від пристрою',
                        'Аудіопристрій перервав роботу (від’єдналася гарнітура). Перепідключіть мікрофон або перейдіть у режим слухача. Перегляд відео продовжується без зупинки.',
                        '<button type="button" class="d-btn-outline" style="padding:4px 10px;font-size:11.5px;" onclick="reconnectVoice()">↻ Перепідключити</button>' +
                        '<button type="button" class="d-btn-green" style="padding:4px 10px;font-size:11.5px;" onclick="leaveVoiceChat(true).then(() => toggleVoiceChat(true))">🎧 Тільки слухати</button>'
                    );
                    showToast('Мікрофон від’єднано. Відео грає, можна слухати.', 'warning');
                };
            });
        }

        localStream = acquiredStream;
        const startMuted = listenOnly || (forceMuted !== null ? !!forceMuted : !!getTerasaSettings().joinVoiceMuted);
        inVoice = true;
        voiceMuted = startMuted;
        voiceDeafened = false;

        if (localStream) {
            localStream.getAudioTracks().forEach(t => t.enabled = !startMuted);
        }

        setupLocalVoiceMeter(localStream);
        startVoiceStatsMonitor();
        voiceJoining = false;
        updateVoiceButtons();

        await conn.invoke('JoinVoice', currentRoom.code).catch(() => {});
        if (startMuted) {
            await conn.invoke('SetVoiceMute', currentRoom.code, true).catch(() => {});
        }
        if (listenOnly) {
            showToast('Ви увійшли в голос як слухач (лише прослуховування)', 'success');
        } else {
            showToast(startMuted ? 'Голос підключено (мікрофон на паузі)' : 'Ви підключилися до голосового чату', 'success');
        }
    } finally {
        voiceJoining = false;
        updateVoiceButtons();
    }
}

function handleMicError(err) {
    const name = err?.name || 'Error';
    const listenBtn = '<button type="button" class="d-btn-green" style="padding:4px 10px;font-size:11.5px;" onclick="toggleVoiceChat(true)">🎧 Увійти як слухач</button>';
    const retryBtn = '<button type="button" class="d-btn-outline" style="padding:4px 10px;font-size:11.5px;" onclick="toggleVoiceChat(false)">↻ Спробувати знову</button>';

    if (name === 'NotFoundError' || name === 'DevicesNotFoundError') {
        showVoiceBanner(
            'warn',
            '🎙 Аудіопристрій не знайдено',
            'Браузер не виявив підключеного мікрофона чи гарнітури. Перевірте з’єднання або приєднайтеся в режимі «Тільки слухати». Перегляд відео продовжується без зупинки.',
            listenBtn + retryBtn
        );
        showToast('Мікрофон не виявлено. Відео продовжує грати, можна увійти як слухач.', 'warning');
    } else if (name === 'NotReadableError' || name === 'TrackStartError' || name === 'AbortError') {
        showVoiceBanner(
            'warn',
            '🎙 Мікрофон зайнятий іншою програмою',
            'Мікрофон використовується іншим додатком (Discord, Zoom, Skype, OBS, Telegram тощо) або заблокований ОС. Закрийте програми, що використовують аудіо, і натисніть «Спробувати знову». Відео працює без зупинки.',
            retryBtn + listenBtn
        );
        showToast('Мікрофон зайнятий іншою програмою (Discord/Zoom). Закрийте її та повторіть спробу. Відео працює далі.', 'warning');
    } else if (name === 'NotAllowedError' || name === 'PermissionDeniedError' || name === 'SecurityError') {
        showVoiceBanner(
            'error',
            '🔒 Відмова в доступі до мікрофона',
            'Браузер або операційна система заблокували доступ до мікрофона. Натисніть на значок замка/налаштувань в адресному рядку браузера (біля URL), увімкніть дозвіл для «Мікрофон» та спробуйте знову. Перегляд відео триває без змін.',
            retryBtn + listenBtn
        );
        showToast('Доступ до мікрофона заблоковано в браузері. Дозвольте його біля URL або увійдіть як слухач.', 'error');
    } else {
        showVoiceBanner(
            'error',
            `🎙 Не вдалося увімкнути мікрофон (${name})`,
            (err?.message || 'Перевірте налаштування звуку на пристрої.') + ' Перегляд відео працює безперервно.',
            retryBtn + listenBtn
        );
        showToast(`Помилка мікрофона (${name}). Перегляд відео триває.`, 'warning');
    }
}

function handleIceFailed(peerConnId, peerName) {
    const name = peerName || 'учасником';
    showVoiceBanner(
        'error',
        `❌ Збій голосового зв’язку (ICE failed) із ${escapeHtml(name)}`,
        'Пряме WebRTC P2P/TURN з’єднання заблоковано мережею, фаєрволом або VPN. Відео продовжує працювати без зупинки — спробуйте перепідключити голос або слухати в режимі слухача.',
        '<button type="button" class="d-btn-accent" style="padding:4px 10px;font-size:11.5px;" onclick="reconnectVoice()">↻ Перепідключити голос</button>' +
        '<button type="button" class="d-btn-green" style="padding:4px 10px;font-size:11.5px;" onclick="leaveVoiceChat(true).then(() => toggleVoiceChat(true))">🎧 Тільки слухати</button>'
    );
    showToast(`⚠️ Голосовий зв’язок (ICE failed) із ${name} перервано. Відео продовжує відтворюватися.`, 'warning');
    if (peerConnId && voicePeers[peerConnId]) {
        closeVoicePeer(peerConnId);
    }
}

async function leaveVoiceChat(notifyServer = true) {
    if (voiceReconnectTimer) { clearTimeout(voiceReconnectTimer); voiceReconnectTimer = null; }
    const wasInVoice = inVoice;
    inVoice = false;
    voiceMuted = false;
    voiceDeafened = false;
    window._localSpeaking = false;

    if (voiceMeterTimer) { clearInterval(voiceMeterTimer); voiceMeterTimer = null; }
    if (voiceStatsTimer) { clearInterval(voiceStatsTimer); voiceStatsTimer = null; }
    if (typeof restoreDuckingImmediate === 'function') restoreDuckingImmediate();

    if (localAnalyserSrc) { try { localAnalyserSrc.disconnect(); } catch { } localAnalyserSrc = null; }
    localAnalyser = null;

    Object.keys(voicePeers).forEach(closeVoicePeer);
    Object.keys(pendingIceByPeer).forEach(k => delete pendingIceByPeer[k]);

    if (localStream) {
        localStream.getTracks().forEach(t => { t.onended = null; t.stop(); });
        localStream = null;
    }
    if (voiceAudioCtx) {
        try { voiceAudioCtx.close(); } catch { }
        voiceAudioCtx = null;
    }

    clearVoiceBanner();
    updateVoiceButtons();
    if (notifyServer && wasInVoice && conn && currentRoom) {
        await conn.invoke('LeaveVoice', currentRoom.code).catch(() => {});
    }
    if (typeof renderVoiceChips === 'function') renderVoiceChips();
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
        if (!ctx) return { src: null, analyser: null };
        const src = ctx.createMediaStreamSource(stream);
        const analyser = ctx.createAnalyser();
        analyser.fftSize = 256;
        src.connect(analyser);
        return { src, analyser };
    } catch {
        return { src: null, analyser: null };
    }
}

function setupLocalVoiceMeter(stream) {
    if (localAnalyserSrc) { try { localAnalyserSrc.disconnect(); } catch { } localAnalyserSrc = null; }
    if (stream) {
        const res = createStreamAnalyser(stream);
        localAnalyserSrc = res.src;
        localAnalyser = res.analyser;
    } else {
        localAnalyser = null;
    }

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
        if (conn?.connectionId) {
            const myEl = document.querySelector(`.voice-chip[data-vconn="${safeCssEscape(conn.connectionId)}"]`);
            if (myEl) myEl.classList.toggle('speaking', localNow);
        }

        let anySpeaking = localNow;
        for (const [pid, peer] of Object.entries(voicePeers)) {
            const sp = checkLevel(peer.analyser);
            if (sp) anySpeaking = true;
            if (peer.speaking !== sp) {
                peer.speaking = sp;
                const el = document.querySelector(`.voice-chip[data-vconn="${safeCssEscape(pid)}"]`);
                if (el) el.classList.toggle('speaking', sp);
            }
        }
        if (typeof updateAutoDucking === 'function') updateAutoDucking(anySpeaking);
    }, 140);
}

async function createVoicePeerConnection(peerConnId, isInitiator) {
    if (!inVoice || !peerConnId) return null;
    if (voicePeers[peerConnId]) return voicePeers[peerConnId];

    const pc = new RTCPeerConnection(VOICE_ICE_CONFIG);
    const earlyIce = pendingIceByPeer[peerConnId] || [];
    delete pendingIceByPeer[peerConnId];

    const peerState = {
        pc,
        isInitiator: !!isInitiator,
        audioEl: null,
        audioSrc: null,
        gainNode: null,
        analyser: null,
        volume: getPeerVolume(peerConnId),
        iceQueue: earlyIce,
        speaking: false,
        disconnectTimer: null,
        iceRestarted: false
    };
    voicePeers[peerConnId] = peerState;

    if (localStream) {
        localStream.getTracks().forEach(track => pc.addTrack(track, localStream));
    } else if (typeof pc.addTransceiver === 'function') {
        pc.addTransceiver('audio', { direction: 'recvonly' });
    }

    pc.onicecandidate = (ev) => {
        if (ev.candidate && conn && currentRoom && inVoice) {
            conn.invoke('SendVoiceSignal', currentRoom.code, peerConnId, 'ice', JSON.stringify(ev.candidate)).catch(() => {});
        }
    };

    pc.ontrack = (ev) => {
        // Force minimal jitter-buffer delay for real-time voice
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
            audio.volume = Math.min(1, peerState.volume);
            audio.muted = voiceDeafened;
            const sink = document.getElementById('voice-audio-sink');
            if (sink) sink.appendChild(audio);
            peerState.audioEl = audio;
        }
        if (audio.srcObject !== remoteStream) {
            audio.srcObject = remoteStream;
        }
        peerState.volume = getPeerVolume(peerConnId);

        // Single shared MediaStreamAudioSourceNode -> both GainNode (0-200% boost) and AnalyserNode (speaking indicator)
        try {
            const ctx = ensureVoiceAudioCtx();
            if (ctx && !peerState.audioSrc) {
                const src = ctx.createMediaStreamSource(remoteStream);
                const gain = ctx.createGain();
                gain.gain.value = voiceDeafened ? 0 : peerState.volume;
                src.connect(gain);

                let panner = null;
                if (typeof ctx.createStereoPanner === 'function') {
                    panner = ctx.createStereoPanner();
                    gain.connect(panner);
                    panner.connect(ctx.destination);
                } else {
                    gain.connect(ctx.destination);
                }

                const analyser = ctx.createAnalyser();
                analyser.fftSize = 256;
                src.connect(analyser);

                peerState.audioSrc = src;
                peerState.gainNode = gain;
                peerState.pannerNode = panner;
                peerState.analyser = analyser;
                rebalanceSpatialPans();
            }
        } catch { }

        applyPeerVolumeOutput(peerState);
        audio.play().catch((err) => {
            if (err?.name === 'NotAllowedError') {
                showVoiceBanner(
                    'warn',
                    '🔇 Браузер призупинив автовідтворення голосу',
                    'Натисніть кнопку праворуч, щоб увімкнути звук співрозмовників.',
                    '<button type="button" class="d-btn-green" style="padding:4px 10px;font-size:11.5px;" onclick="unlockVoicePlayback()">🔊 Увімкнути звук голосу</button>'
                );
            }
        });
        if (typeof renderParticipants === 'function') renderParticipants(roomParticipants);
    };

    const getPeerName = () => {
        const p = (typeof roomParticipants !== 'undefined' ? roomParticipants : []).find(x => x.connectionId === peerConnId);
        return p?.username || 'учасником';
    };

    pc.oniceconnectionstatechange = () => {
        if (!inVoice || voicePeers[peerConnId]?.pc !== pc) return;
        const st = pc.iceConnectionState;
        if (st === 'connected' || st === 'completed') {
            peerState.iceRestarted = false;
            if (peerState.disconnectTimer) { clearTimeout(peerState.disconnectTimer); peerState.disconnectTimer = null; }
            if (!hasAnyUnhealthyPeer()) clearVoiceBanner();
        } else if (st === 'disconnected') {
            if (peerState.disconnectTimer) clearTimeout(peerState.disconnectTimer);
            showVoiceBanner(
                'warn',
                `⚠️ Нестабільний голосовий зв’язок із ${getPeerName()}`,
                'Відновлюємо WebRTC-з’єднання автоматично. Відео продовжує працювати без зупинки...',
                '<button type="button" class="d-btn-outline" style="padding:4px 10px;font-size:11.5px;" onclick="reconnectVoice()">↻ Перепідключити</button>'
            );
            peerState.disconnectTimer = setTimeout(async () => {
                if (!inVoice || voicePeers[peerConnId]?.pc !== pc) return;
                if (pc.iceConnectionState === 'disconnected' && !peerState.iceRestarted && peerState.isInitiator && typeof pc.restartIce === 'function') {
                    try {
                        peerState.iceRestarted = true;
                        pc.restartIce();
                        const offer = await pc.createOffer({ iceRestart: true });
                        offer.sdp = tuneOpusLowLatency(offer.sdp);
                        await pc.setLocalDescription(offer);
                        await conn.invoke('SendVoiceSignal', currentRoom.code, peerConnId, 'offer', JSON.stringify(offer)).catch(() => {});
                        return;
                    } catch { }
                }
                if (pc.iceConnectionState === 'disconnected' || pc.iceConnectionState === 'failed') {
                    handleIceFailed(peerConnId, getPeerName());
                }
            }, 4500);
        } else if (st === 'failed') {
            handleIceFailed(peerConnId, getPeerName());
        }
    };

    pc.onconnectionstatechange = () => {
        if (voicePeers[peerConnId]?.pc !== pc) return;
        if (pc.connectionState === 'failed') {
            handleIceFailed(peerConnId, getPeerName());
        } else if (pc.connectionState === 'closed') {
            closeVoicePeer(peerConnId);
        }
    };

    if (isInitiator) {
        try {
            const offer = await pc.createOffer();
            offer.sdp = tuneOpusLowLatency(offer.sdp);
            await pc.setLocalDescription(offer);
            await conn.invoke('SendVoiceSignal', currentRoom.code, peerConnId, 'offer', JSON.stringify(offer)).catch(() => {});
        } catch {
            closeVoicePeer(peerConnId);
            return null;
        }
    }

    return peerState;
}

async function handleVoiceSignal(sig) {
    if (!inVoice || !sig?.fromConnectionId || !sig?.payload) return;
    const fromId = sig.fromConnectionId;

    try {
        if (sig.signalType === 'offer') {
            const peer = await createVoicePeerConnection(fromId, false);
            if (!peer) return;

            // Handle simultaneous-offer WebRTC glare using deterministic polite-peer tie-breaker
            if (peer.pc.signalingState !== 'stable') {
                const isPolite = String(conn?.connectionId || '') < String(fromId);
                if (!isPolite) return;
                try { await peer.pc.setLocalDescription({ type: 'rollback' }); } catch { }
            }

            await peer.pc.setRemoteDescription(new RTCSessionDescription(JSON.parse(sig.payload)));
            const answer = await peer.pc.createAnswer();
            answer.sdp = tuneOpusLowLatency(answer.sdp);
            await peer.pc.setLocalDescription(answer);
            await conn.invoke('SendVoiceSignal', currentRoom.code, fromId, 'answer', JSON.stringify(answer)).catch(() => {});
            await flushIceQueue(peer);
        } else if (sig.signalType === 'answer') {
            const peer = voicePeers[fromId];
            if (!peer || peer.pc.signalingState !== 'have-local-offer') return;
            await peer.pc.setRemoteDescription(new RTCSessionDescription(JSON.parse(sig.payload)));
            await flushIceQueue(peer);
        } else if (sig.signalType === 'ice') {
            const cand = new RTCIceCandidate(JSON.parse(sig.payload));
            const peer = voicePeers[fromId];
            if (!peer) {
                (pendingIceByPeer[fromId] ||= []).push(cand);
                if (pendingIceByPeer[fromId].length > 40) pendingIceByPeer[fromId].shift();
                return;
            }
            if (peer.pc.remoteDescription && peer.pc.remoteDescription.type) {
                await peer.pc.addIceCandidate(cand);
            } else {
                peer.iceQueue.push(cand);
            }
        }
    } catch { }
}

async function flushIceQueue(peer) {
    if (!peer || !peer.pc) return;
    while (peer.iceQueue.length) {
        const c = peer.iceQueue.shift();
        try { await peer.pc.addIceCandidate(c); } catch { }
    }
}

async function reconnectVoice() {
    if (voiceJoining) return;
    if (!conn || !currentRoom) {
        showToast('Спочатку увійдіть у кімнату', 'warning');
        return;
    }
    const wasListen = !localStream;
    const wasMuted = voiceMuted;
    showToast('Перепідключення голосового чату...', 'info');
    await leaveVoiceChat(true);
    if (!conn || !currentRoom) return;
    voiceReconnectTimer = setTimeout(() => {
        voiceReconnectTimer = null;
        if (conn && currentRoom && !inVoice) {
            toggleVoiceChat(wasListen, wasMuted);
        }
    }, 300);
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
        let bestMs = null;
        let relay = false;
        for (const p of peers) {
            try {
                const stats = await p.pc.getStats();
                stats.forEach(rep => {
                    if (rep.type === 'candidate-pair' && rep.state === 'succeeded' && (rep.nominated || rep.selected || typeof rep.currentRoundTripTime === 'number')) {
                        if (typeof rep.currentRoundTripTime === 'number') {
                            const ms = Math.round(rep.currentRoundTripTime * 1000);
                            if (bestMs === null || ms < bestMs) {
                                bestMs = ms;
                                const loc = rep.localCandidateId ? stats.get(rep.localCandidateId) : null;
                                const rem = rep.remoteCandidateId ? stats.get(rep.remoteCandidateId) : null;
                                relay = (loc?.candidateType === 'relay') || (rem?.candidateType === 'relay');
                            }
                        }
                    }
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
    delete pendingIceByPeer[peerConnId];
    const peer = voicePeers[peerConnId];
    if (!peer) return;
    if (peer.disconnectTimer) { clearTimeout(peer.disconnectTimer); peer.disconnectTimer = null; }
    try { peer.pc.close(); } catch { }
    if (peer.audioSrc) { try { peer.audioSrc.disconnect(); } catch { } }
    if (peer.gainNode) { try { peer.gainNode.disconnect(); } catch { } }
    if (peer.pannerNode) { try { peer.pannerNode.disconnect(); } catch { } }
    if (peer.analyser) { try { peer.analyser.disconnect(); } catch { } }
    if (peer.audioEl) {
        peer.audioEl.srcObject = null;
        peer.audioEl.remove();
    }
    delete voicePeers[peerConnId];
    rebalanceSpatialPans();
}

// Release microphone immediately if tab is closed or navigated away
window.addEventListener('pagehide', () => {
    if (localStream) {
        try { localStream.getTracks().forEach(t => { t.onended = null; t.stop(); }); } catch { }
        localStream = null;
    }
});
