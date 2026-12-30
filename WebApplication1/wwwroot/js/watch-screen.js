// @ts-nocheck
// Terasa Watch Together — Live WebRTC Screen / Tab Stream Module
// Host broadcasts an ad-free browser tab (with uBlock/AdBlock + stereo tab audio) directly to all viewers via P2P WebRTC.

const SCREEN_PRESETS = {
    '720p30': { width: 1280, height: 720, frameRate: 30, maxBitrate: 2_500_000, label: '720p · 30 fps' },
    '1080p30': { width: 1920, height: 1080, frameRate: 30, maxBitrate: 4_500_000, label: '1080p · 30 fps' },
    '1080p60': { width: 1920, height: 1080, frameRate: 60, maxBitrate: 6_500_000, label: '1080p · 60 fps' }
};

let screenShareState = null;       // { active, streamerConnectionId, streamerName, title, hasAudio, quality }
let isLocalScreenStreaming = false;
let localScreenStream = null;
let localScreenQuality = '1080p30';
let screenStarting = false;

// Star topology: streamer maintains one RTCPeerConnection per viewer
const screenStreamerPeers = {};    // viewerConnId -> { pc, username, iceQueue, iceRestarted }

// Viewer maintains one RTCPeerConnection to active streamer
let screenViewerPc = null;
let screenViewerStreamerId = null;
let screenViewerIceQueue = [];
let screenRemoteStream = null;
let screenStatsTimer = null;
let screenDuckFactor = 1.0;

let screenViewerVolume = (() => {
    try {
        const v = parseFloat(localStorage.getItem('terasa_screen_vol') || '1');
        return Number.isFinite(v) ? Math.max(0, Math.min(1, v)) : 1;
    } catch {
        return 1;
    }
})();
let screenViewerMuted = false;

function getScreenIceConfig() {
    if (typeof VOICE_ICE_CONFIG !== 'undefined' && VOICE_ICE_CONFIG && Array.isArray(VOICE_ICE_CONFIG.iceServers)) {
        return {
            iceServers: VOICE_ICE_CONFIG.iceServers,
            bundlePolicy: 'max-bundle',
            rtcpMuxPolicy: 'require',
            iceCandidatePoolSize: 4
        };
    }
    return {
        iceServers: [
            { urls: 'stun:stun.l.google.com:19302' },
            { urls: 'stun:stun.cloudflare.com:3478' }
        ],
        bundlePolicy: 'max-bundle',
        rtcpMuxPolicy: 'require'
    };
}

// High-quality stereo Opus for movies/music (disables mono speech compression)
function tuneScreenStereoOpus(sdp) {
    if (!sdp) return sdp;
    return sdp.replace(/a=fmtp:(\d+)\s+([^\r\n]+)/g, (match, pt, params) => {
        if (!sdp.includes(`a=rtpmap:${pt} opus/`)) return match;
        let p = params;
        if (!p.includes('stereo=')) p += ';stereo=1';
        if (!p.includes('sprop-stereo=')) p += ';sprop-stereo=1';
        if (!p.includes('useinbandfec=')) p += ';useinbandfec=1';
        if (!p.includes('maxaveragebitrate=')) p += ';maxaveragebitrate=160000';
        return `a=fmtp:${pt} ${p}`;
    });
}

function getEffectiveBitrateForViewerCount(qualityKey, viewerCount) {
    const preset = SCREEN_PRESETS[qualityKey] || SCREEN_PRESETS['1080p30'];
    const base = preset.maxBitrate;
    // Gently scale per-peer bitrate when streaming P2P to many viewers to avoid choking host upload
    if (viewerCount >= 7) return Math.min(base, 2_000_000);
    if (viewerCount >= 4) return Math.min(base, 3_200_000);
    return base;
}

async function applySenderVideoParams(pc, qualityKey) {
    try {
        const viewersCount = Math.max(1, Object.keys(screenStreamerPeers).length);
        const targetBitrate = getEffectiveBitrateForViewerCount(qualityKey, viewersCount);
        const preset = SCREEN_PRESETS[qualityKey] || SCREEN_PRESETS['1080p30'];

        const senders = pc.getSenders ? pc.getSenders() : [];
        for (const sender of senders) {
            if (!sender.track || sender.track.kind !== 'video') continue;
            const params = sender.getParameters ? sender.getParameters() : {};
            if (!params.encodings || !params.encodings.length) {
                params.encodings = [{}];
            }
            params.encodings[0].maxBitrate = targetBitrate;
            params.encodings[0].maxFramerate = preset.frameRate;
            if ('degradationPreference' in params) {
                params.degradationPreference = 'maintain-framerate';
            }
            await sender.setParameters(params).catch(() => {});
        }
    } catch { }
}

function rebalanceAllStreamerBitrates() {
    if (!isLocalScreenStreaming) return;
    Object.values(screenStreamerPeers).forEach(peer => {
        if (peer?.pc) applySenderVideoParams(peer.pc, localScreenQuality);
    });
}

function pauseUnderlyingRoomPlayers() {
    try {
        if (typeof htmlVideo !== 'undefined' && htmlVideo && !htmlVideo.paused) {
            if (typeof suppressEvents === 'function') suppressEvents(900);
            htmlVideo.pause();
        }
    } catch { }
    try {
        if (typeof ytPlayer !== 'undefined' && ytPlayer && typeof ytPlayer.pauseVideo === 'function') {
            if (typeof suppressEvents === 'function') suppressEvents(900);
            ytPlayer.pauseVideo();
        }
    } catch { }
}

function canStartScreenShareNow() {
    if (typeof currentRoom === 'undefined' || !currentRoom) return false;
    if (typeof conn === 'undefined' || !conn || conn.state !== 'Connected') return false;
    if (typeof canControlPlayer === 'function') return canControlPlayer();
    return !!(typeof isHost !== 'undefined' && isHost);
}

function updateScreenShareButtonUI() {
    const btn = document.getElementById('btn-screen-share');
    if (!btn) return;

    const hasRoom = !!(typeof currentRoom !== 'undefined' && currentRoom && typeof conn !== 'undefined' && conn && conn.state === 'Connected');
    if (!hasRoom) {
        btn.style.display = 'none';
        return;
    }

    const canStart = canStartScreenShareNow();
    const canStopOthers = !!(screenShareState?.active && typeof canModerateRoom === 'function' && canModerateRoom());

    if (isLocalScreenStreaming) {
        btn.style.display = 'inline-flex';
        btn.className = 'd-btn-accent';
        btn.textContent = '⏹ Стоп стрім';
        btn.title = 'Завершити трансляцію вкладки';
    } else if (canStart || canStopOthers) {
        btn.style.display = 'inline-flex';
        btn.className = 'd-btn-outline';
        btn.textContent = '📺 Стрім вкладки';
        btn.title = 'Транслювати вкладку браузера зі звуком і вашим AdBlock для всіх';
    } else {
        btn.style.display = 'none';
    }
}

function openScreenShareModal() {
    if (isLocalScreenStreaming) {
        stopTabScreenShare(true);
        return;
    }
    if (!canStartScreenShareNow()) {
        showToast('Запускати трансляцію вкладки може лише хост кімнати (або увімкніть режим «Керують усі»).', 'warning');
        return;
    }
    if (!navigator.mediaDevices || typeof navigator.mediaDevices.getDisplayMedia !== 'function') {
        showToast('Трансляція вкладки підтримується на ПК (Chrome, Edge, Firefox). На телефоні можна дивитися стрім хоста.', 'warning');
        return;
    }

    const bg = document.getElementById('screen-share-bg');
    if (!bg) return;
    const titleInp = document.getElementById('ss-title');
    if (titleInp && !titleInp.value.trim()) {
        titleInp.value = currentRoom?.videoTitle && currentRoom.videoTitle !== 'Оберіть відео для перегляду'
            ? currentRoom.videoTitle
            : 'Фільм (без реклами)';
    }
    bg.classList.add('open');
}

function closeScreenShareModal() {
    const bg = document.getElementById('screen-share-bg');
    if (bg) bg.classList.remove('open');
}

async function startTabScreenShare() {
    if (screenStarting || isLocalScreenStreaming) return;
    if (!canStartScreenShareNow()) {
        showToast('Немає активного з’єднання з кімнатою або прав хоста.', 'error');
        return;
    }
    if (!navigator.mediaDevices || typeof navigator.mediaDevices.getDisplayMedia !== 'function') {
        showToast('Ваш браузер не підтримує захоплення вкладки (getDisplayMedia).', 'error');
        return;
    }

    const title = (document.getElementById('ss-title')?.value || '').trim() || 'Трансляція вкладки';
    const qualityKey = document.getElementById('ss-quality')?.value || '1080p30';
    const wantAudio = document.getElementById('ss-audio') ? !!document.getElementById('ss-audio').checked : true;
    const preset = SCREEN_PRESETS[qualityKey] || SCREEN_PRESETS['1080p30'];

    const startBtn = document.getElementById('btn-ss-start');
    screenStarting = true;
    if (startBtn) { startBtn.disabled = true; startBtn.textContent = '⏳ Оберіть вкладку...'; }

    try {
        const displayOpts = {
            video: {
                width: { ideal: preset.width, max: 1920 },
                height: { ideal: preset.height, max: 1080 },
                frameRate: { ideal: preset.frameRate, max: preset.frameRate },
                cursor: 'never'
            },
            audio: wantAudio
                ? {
                    echoCancellation: false,
                    noiseSuppression: false,
                    autoGainControl: false,
                    channelCount: 2,
                    sampleRate: 48000
                }
                : false,
            preferCurrentTab: false,
            selfBrowserSurface: 'exclude',
            systemAudio: wantAudio ? 'include' : 'exclude',
            surfaceSwitching: 'include'
        };

        let stream;
        try {
            stream = await navigator.mediaDevices.getDisplayMedia(displayOpts);
        } catch (firstErr) {
            if (firstErr?.name === 'NotAllowedError' || firstErr?.name === 'AbortError') {
                throw firstErr;
            }
            // Fallback with simpler constraints for older browsers/Firefox
            stream = await navigator.mediaDevices.getDisplayMedia({
                video: { width: { ideal: preset.width }, height: { ideal: preset.height }, frameRate: { ideal: preset.frameRate } },
                audio: wantAudio
            });
        }

        const videoTracks = stream.getVideoTracks();
        if (!videoTracks.length) {
            stream.getTracks().forEach(t => t.stop());
            showToast('Не вдалося отримати відеопотік вкладки.', 'error');
            return;
        }

        const videoTrack = videoTracks[0];
        if ('contentHint' in videoTrack) {
            try { videoTrack.contentHint = 'motion'; } catch { }
        }

        const audioTracks = stream.getAudioTracks();
        const hasAudio = audioTracks.length > 0;
        if (wantAudio && !hasAudio) {
            showToast('⚠️ Вкладку захоплено без звуку! Щоб був звук фільму, обирайте саме «Вкладка Chrome/Edge» і ставте галочку «Поділитися звуком вкладки».', 'warning');
        }

        // Stop any existing viewer connection cleanly
        closeViewerScreenConnection();

        localScreenStream = stream;
        localScreenQuality = qualityKey;
        isLocalScreenStreaming = true;

        videoTrack.onended = () => {
            if (isLocalScreenStreaming) {
                stopTabScreenShare(true);
            }
        };

        pauseUnderlyingRoomPlayers();
        closeScreenShareModal();

        // Notify room via SignalR
        await conn.invoke('StartScreenShare', currentRoom.code, title, hasAudio, qualityKey);

        renderScreenOverlay({
            active: true,
            streamerConnectionId: conn.connectionId,
            streamerName: typeof AppState !== 'undefined' ? AppState.username() : 'Ви',
            title,
            hasAudio,
            quality: qualityKey
        }, true);

        attachStreamToScreenVideo(localScreenStream, true);
        startScreenStatsLoop();
        updateScreenShareButtonUI();
        showToast(`📺 Трансляцію «${title}» запущено (${preset.label})!`, 'success');
    } catch (err) {
        if (err?.name === 'NotAllowedError' || err?.name === 'AbortError') {
            showToast('Вибір вкладки скасовано.', 'info');
        } else {
            showToast('Не вдалося запустити трансляцію вкладки.', 'error');
        }
    } finally {
        screenStarting = false;
        if (startBtn) { startBtn.disabled = false; startBtn.textContent = '📺 Обрати вкладку і почати'; }
    }
}

async function stopTabScreenShare(notifyServer = true) {
    const wasStreaming = isLocalScreenStreaming;
    const activeState = screenShareState;

    if (notifyServer && typeof conn !== 'undefined' && conn && conn.state === 'Connected' && typeof currentRoom !== 'undefined' && currentRoom) {
        if (wasStreaming || (activeState?.active && typeof canModerateRoom === 'function' && canModerateRoom())) {
            await conn.invoke('StopScreenShare', currentRoom.code).catch(() => {});
        }
    }

    cleanupScreenShareLocal(true);
}

function cleanupScreenShareLocal(restorePlayer = false) {
    isLocalScreenStreaming = false;
    screenShareState = null;

    if (screenStatsTimer) {
        clearInterval(screenStatsTimer);
        screenStatsTimer = null;
    }

    if (localScreenStream) {
        localScreenStream.getTracks().forEach(t => {
            try { t.onended = null; t.stop(); } catch { }
        });
        localScreenStream = null;
    }

    Object.keys(screenStreamerPeers).forEach(closeStreamerPeer);
    closeViewerScreenConnection();
    hideScreenOverlay();
    updateScreenShareButtonUI();

    if (restorePlayer && typeof currentRoom !== 'undefined' && currentRoom) {
        const titleEl = document.getElementById('rm-vtitle');
        if (titleEl && currentRoom.videoTitle) {
            titleEl.textContent = currentRoom.videoTitle;
        }
    }
}

function closeStreamerPeer(viewerConnId) {
    const peer = screenStreamerPeers[viewerConnId];
    if (!peer) return;
    try { peer.pc.onicecandidate = null; peer.pc.oniceconnectionstatechange = null; peer.pc.close(); } catch { }
    delete screenStreamerPeers[viewerConnId];
    updateScreenViewersBadge();
}

function closeViewerScreenConnection() {
    if (screenViewerPc) {
        try {
            screenViewerPc.onicecandidate = null;
            screenViewerPc.ontrack = null;
            screenViewerPc.oniceconnectionstatechange = null;
            screenViewerPc.close();
        } catch { }
        screenViewerPc = null;
    }
    screenViewerStreamerId = null;
    screenViewerIceQueue = [];
    screenRemoteStream = null;

    const vid = document.getElementById('screen-video-el');
    if (vid) {
        try { vid.pause(); vid.srcObject = null; } catch { }
    }
}

// === STREAMER SIDE: create P2P connection to each viewer ===

async function createStreamerPeerForViewer(viewerConnId, viewerUsername) {
    if (!isLocalScreenStreaming || !localScreenStream || !viewerConnId) return;
    if (typeof conn === 'undefined' || !conn || conn.state !== 'Connected' || !currentRoom) return;
    if (viewerConnId === conn.connectionId) return;

    // Replace stale connection if viewer reconnected
    if (screenStreamerPeers[viewerConnId]) {
        closeStreamerPeer(viewerConnId);
    }

    const pc = new RTCPeerConnection(getScreenIceConfig());
    const peerState = {
        pc,
        username: viewerUsername || 'Глядач',
        iceQueue: [],
        iceRestarted: false
    };
    screenStreamerPeers[viewerConnId] = peerState;
    updateScreenViewersBadge();

    localScreenStream.getTracks().forEach(track => {
        pc.addTrack(track, localScreenStream);
    });

    pc.onicecandidate = (ev) => {
        if (ev.candidate && isLocalScreenStreaming && conn && conn.state === 'Connected' && currentRoom) {
            conn.invoke('SendScreenSignal', currentRoom.code, viewerConnId, 'ice', JSON.stringify(ev.candidate)).catch(() => {});
        }
    };

    pc.oniceconnectionstatechange = async () => {
        if (screenStreamerPeers[viewerConnId]?.pc !== pc) return;
        const st = pc.iceConnectionState;
        if (st === 'connected' || st === 'completed') {
            peerState.iceRestarted = false;
            applySenderVideoParams(pc, localScreenQuality);
            updateScreenViewersBadge();
        } else if (st === 'disconnected' && !peerState.iceRestarted) {
            peerState.iceRestarted = true;
            setTimeout(async () => {
                if (screenStreamerPeers[viewerConnId]?.pc !== pc || !isLocalScreenStreaming) return;
                if (pc.iceConnectionState === 'disconnected' || pc.iceConnectionState === 'failed') {
                    try {
                        const offer = await pc.createOffer({ iceRestart: true });
                        offer.sdp = tuneScreenStereoOpus(offer.sdp);
                        await pc.setLocalDescription(offer);
                        await conn.invoke('SendScreenSignal', currentRoom.code, viewerConnId, 'offer', JSON.stringify(offer)).catch(() => {});
                    } catch { }
                }
            }, 2500);
        } else if (st === 'failed' || st === 'closed') {
            closeStreamerPeer(viewerConnId);
        }
    };

    try {
        const offer = await pc.createOffer();
        offer.sdp = tuneScreenStereoOpus(offer.sdp);
        await pc.setLocalDescription(offer);
        await applySenderVideoParams(pc, localScreenQuality);
        rebalanceAllStreamerBitrates();
        await conn.invoke('SendScreenSignal', currentRoom.code, viewerConnId, 'offer', JSON.stringify(offer));
    } catch {
        closeStreamerPeer(viewerConnId);
    }
}

// === VIEWER SIDE: receive streamer's offer and play live video + audio ===

async function handleIncomingScreenOffer(fromConnId, offerDesc) {
    if (isLocalScreenStreaming) return;
    if (typeof conn === 'undefined' || !conn || conn.state !== 'Connected' || !currentRoom) return;

    closeViewerScreenConnection();

    const pc = new RTCPeerConnection(getScreenIceConfig());
    screenViewerPc = pc;
    screenViewerStreamerId = fromConnId;
    screenViewerIceQueue = [];
    screenRemoteStream = new MediaStream();

    setScreenStatusText('⏳ Підключення P2P до трансляції...');

    pc.onicecandidate = (ev) => {
        if (ev.candidate && screenViewerPc === pc && conn && conn.state === 'Connected' && currentRoom) {
            conn.invoke('SendScreenSignal', currentRoom.code, fromConnId, 'ice', JSON.stringify(ev.candidate)).catch(() => {});
        }
    };

    pc.ontrack = (ev) => {
        if (screenViewerPc !== pc) return;
        const stream = (ev.streams && ev.streams[0]) ? ev.streams[0] : screenRemoteStream;
        if (ev.streams && ev.streams[0]) {
            screenRemoteStream = ev.streams[0];
        } else if (ev.track && !screenRemoteStream.getTracks().some(t => t.id === ev.track.id)) {
            screenRemoteStream.addTrack(ev.track);
        }
        attachStreamToScreenVideo(screenRemoteStream, false);
    };

    pc.oniceconnectionstatechange = () => {
        if (screenViewerPc !== pc) return;
        const st = pc.iceConnectionState;
        if (st === 'connected' || st === 'completed') {
            setScreenStatusText('');
        } else if (st === 'disconnected') {
            setScreenStatusText('⚠️ Нестабільний зв’язок зі стрімером — очікування відновлення...');
        } else if (st === 'failed') {
            setScreenStatusText('❌ Зв’язок зі стрімом обірвався (NAT/ICE). Натисніть «↻ Перепідключити».');
        }
    };

    try {
        await pc.setRemoteDescription(new RTCSessionDescription(offerDesc));

        while (screenViewerIceQueue.length) {
            const c = screenViewerIceQueue.shift();
            try { await pc.addIceCandidate(new RTCIceCandidate(c)); } catch { }
        }

        const answer = await pc.createAnswer();
        answer.sdp = tuneScreenStereoOpus(answer.sdp);
        await pc.setLocalDescription(answer);

        await conn.invoke('SendScreenSignal', currentRoom.code, fromConnId, 'answer', JSON.stringify(answer));
    } catch {
        setScreenStatusText('❌ Помилка підключення до стріму. Натисніть «↻ Перепідключити».');
    }
}

async function handleScreenSignal(sig) {
    if (!sig || !sig.fromConnectionId || !sig.payload) return;
    const fromId = sig.fromConnectionId;
    let data;
    try { data = JSON.parse(sig.payload); } catch { return; }

    if (sig.signalType === 'offer') {
        await handleIncomingScreenOffer(fromId, data);
    } else if (sig.signalType === 'answer') {
        const peer = screenStreamerPeers[fromId];
        if (!peer || !peer.pc) return;
        try {
            await peer.pc.setRemoteDescription(new RTCSessionDescription(data));
            while (peer.iceQueue.length) {
                const c = peer.iceQueue.shift();
                try { await peer.pc.addIceCandidate(new RTCIceCandidate(c)); } catch { }
            }
            applySenderVideoParams(peer.pc, localScreenQuality);
        } catch { }
    } else if (sig.signalType === 'ice') {
        if (isLocalScreenStreaming) {
            const peer = screenStreamerPeers[fromId];
            if (!peer || !peer.pc) return;
            if (peer.pc.remoteDescription) {
                try { await peer.pc.addIceCandidate(new RTCIceCandidate(data)); } catch { }
            } else {
                peer.iceQueue.push(data);
            }
        } else if (screenViewerPc && screenViewerStreamerId === fromId) {
            if (screenViewerPc.remoteDescription) {
                try { await screenViewerPc.addIceCandidate(new RTCIceCandidate(data)); } catch { }
            } else {
                screenViewerIceQueue.push(data);
            }
        }
    }
}

// === SIGNALR EVENT HANDLERS (wired from watch.html) ===

function handleRoomStateScreenShare(dto) {
    if (!dto || !dto.active) {
        if (!isLocalScreenStreaming) {
            screenShareState = null;
            hideScreenOverlay();
        }
        updateScreenShareButtonUI();
        return;
    }
    handleScreenShareStarted(dto, true);
}

function handleScreenShareStarted(dto, isLateJoin = false) {
    if (!dto || !dto.active) return;
    screenShareState = dto;

    const myConnId = typeof conn !== 'undefined' && conn ? conn.connectionId : '';
    const amStreamer = isLocalScreenStreaming && dto.streamerConnectionId === myConnId;

    pauseUnderlyingRoomPlayers();
    renderScreenOverlay(dto, amStreamer);
    updateScreenShareButtonUI();

    if (!amStreamer) {
        setScreenStatusText('⏳ Підключення до трансляції хоста...');
        if (isLateJoin && typeof conn !== 'undefined' && conn && conn.state === 'Connected' && currentRoom) {
            conn.invoke('RequestScreenShare', currentRoom.code).catch(() => {});
        }
        startScreenStatsLoop();
        if (!isLateJoin) {
            showToast(`📺 ${dto.streamerName} запустив трансляцію: ${dto.title}`, 'info');
        }
    }
}

function handleScreenShareStopped(payload) {
    const hadActive = isLocalScreenStreaming || !!screenShareState?.active;
    cleanupScreenShareLocal(true);
    if (hadActive && payload?.reason) {
        showToast(`📺 ${payload.reason}`, 'info');
    }
}

async function handleScreenViewersList(viewers) {
    if (!isLocalScreenStreaming || !Array.isArray(viewers)) return;
    for (const v of viewers) {
        if (v?.connectionId) {
            await createStreamerPeerForViewer(v.connectionId, v.username);
        }
    }
    updateScreenViewersBadge();
}

async function handleScreenViewerJoined(viewer) {
    if (!isLocalScreenStreaming || !viewer?.connectionId) return;
    await createStreamerPeerForViewer(viewer.connectionId, viewer.username);
}

function handleScreenViewerLeft(viewerConnId) {
    if (!viewerConnId) return;
    closeStreamerPeer(viewerConnId);
}

async function reconnectScreenShareViewer() {
    if (isLocalScreenStreaming) return;
    if (typeof conn === 'undefined' || !conn || conn.state !== 'Connected' || !currentRoom) return;
    closeViewerScreenConnection();
    setScreenStatusText('↻ Повторне підключення до трансляції...');
    await conn.invoke('RequestScreenShare', currentRoom.code).catch(() => {});
}

// === VIDEO ELEMENT, VOLUME, DUCKING & OVERLAY UI ===

function applyScreenVolume() {
    const vid = document.getElementById('screen-video-el');
    if (!vid) return;
    if (isLocalScreenStreaming) {
        vid.muted = true;
        return;
    }
    const effective = Math.max(0, Math.min(1, screenViewerVolume * screenDuckFactor));
    vid.volume = effective;
    vid.muted = screenViewerMuted;

    const mBtn = document.getElementById('btn-ss-mute');
    if (mBtn) {
        mBtn.textContent = (screenViewerMuted || screenViewerVolume === 0) ? '🔇' : (screenViewerVolume < 0.5 ? '🔉' : '🔊');
    }
    const slider = document.getElementById('ss-vol-slider');
    if (slider) slider.value = String(Math.round(screenViewerVolume * 100));
}

function setScreenStreamDucking(ducked) {
    screenDuckFactor = ducked ? 0.35 : 1.0;
    applyScreenVolume();
}

function onScreenVolumeInput(val) {
    const num = Math.max(0, Math.min(100, parseInt(val, 10) || 0));
    screenViewerVolume = num / 100;
    if (screenViewerVolume > 0 && screenViewerMuted) screenViewerMuted = false;
    try { localStorage.setItem('terasa_screen_vol', String(screenViewerVolume)); } catch { }
    applyScreenVolume();
}

function toggleScreenViewerMute() {
    if (isLocalScreenStreaming) return;
    screenViewerMuted = !screenViewerMuted;
    applyScreenVolume();
}

function unlockScreenViewerAudio() {
    const vid = document.getElementById('screen-video-el');
    const banner = document.getElementById('screen-unlock-audio');
    screenViewerMuted = false;
    applyScreenVolume();
    if (vid) vid.play().catch(() => {});
    if (banner) banner.style.display = 'none';
}

function attachStreamToScreenVideo(stream, isLocalPreview) {
    const vid = document.getElementById('screen-video-el');
    const unlockBtn = document.getElementById('screen-unlock-audio');
    if (!vid || !stream) return;

    vid.srcObject = stream;
    vid.playsInline = true;
    vid.autoplay = true;

    if (isLocalPreview) {
        vid.muted = true;
        if (unlockBtn) unlockBtn.style.display = 'none';
        vid.play().catch(() => {});
        setScreenStatusText('');
        return;
    }

    applyScreenVolume();
    const playPromise = vid.play();
    if (playPromise && typeof playPromise.catch === 'function') {
        playPromise.then(() => {
            if (unlockBtn) unlockBtn.style.display = 'none';
            setScreenStatusText('');
        }).catch(() => {
            // Browser blocked autoplay with sound — start muted and show prominent unmute button
            vid.muted = true;
            vid.play().catch(() => {});
            if (unlockBtn) unlockBtn.style.display = 'inline-flex';
            setScreenStatusText('');
        });
    }
}

function toggleScreenFullscreen() {
    const box = document.getElementById('video-box') || document.getElementById('screen-video-el');
    if (!box) return;
    if (document.fullscreenElement) {
        document.exitFullscreen?.().catch(() => {});
    } else if (box.requestFullscreen) {
        box.requestFullscreen().catch(() => {});
    } else {
        const vid = document.getElementById('screen-video-el');
        if (vid && vid.webkitEnterFullscreen) {
            try { vid.webkitEnterFullscreen(); } catch { }
        }
    }
}

async function toggleScreenPip() {
    const vid = document.getElementById('screen-video-el');
    if (!vid || !document.pictureInPictureEnabled) {
        showToast('Міні-вікно відео не підтримується в цьому браузері.', 'info');
        return;
    }
    try {
        if (document.pictureInPictureElement) {
            await document.exitPictureInPicture();
        } else {
            await vid.requestPictureInPicture();
        }
    } catch { }
}

function setScreenStatusText(msg) {
    const el = document.getElementById('screen-status-center');
    if (!el) return;
    if (!msg) {
        el.style.display = 'none';
        el.textContent = '';
    } else {
        el.style.display = 'flex';
        el.textContent = msg;
    }
}

function updateScreenViewersBadge() {
    const el = document.getElementById('screen-stats-pill');
    if (!el) return;
    if (isLocalScreenStreaming) {
        const connected = Object.values(screenStreamerPeers).filter(p => {
            const st = p?.pc?.iceConnectionState;
            return st === 'connected' || st === 'completed';
        }).length;
        const total = Object.keys(screenStreamerPeers).length;
        const presetLbl = (SCREEN_PRESETS[localScreenQuality]?.label) || localScreenQuality;
        el.textContent = `👁 ${connected}/${total} · ${presetLbl}`;
    }
}

function startScreenStatsLoop() {
    if (screenStatsTimer) clearInterval(screenStatsTimer);
    screenStatsTimer = setInterval(() => {
        if (isLocalScreenStreaming) {
            updateScreenViewersBadge();
            return;
        }
        const vid = document.getElementById('screen-video-el');
        const el = document.getElementById('screen-stats-pill');
        if (vid && el && vid.videoWidth > 0 && vid.videoHeight > 0) {
            el.textContent = `${vid.videoWidth}×${vid.videoHeight} · P2P`;
        }
    }, 2500);
}

function renderScreenOverlay(dto, amStreamer) {
    const overlay = document.getElementById('screen-stage-overlay');
    if (!overlay) return;

    overlay.classList.add('active');

    const titleEl = document.getElementById('rm-vtitle');
    if (titleEl) {
        titleEl.textContent = `📺 LIVE: ${dto.title || 'Трансляція вкладки'}`;
    }

    const metaEl = document.getElementById('screen-hud-meta');
    if (metaEl) {
        const audioTxt = dto.hasAudio ? '🔊 зі звуком' : '🔇 без звуку';
        metaEl.innerHTML = `<span class="ss-live-dot"></span><strong>LIVE</strong> · ${escapeHtml(dto.streamerName || 'Хост')} · ${escapeHtml(dto.title || 'Вкладка')} <span style="opacity:0.75;">(${audioTxt} · 🛡️ без реклами)</span>`;
    }

    const statsEl = document.getElementById('screen-stats-pill');
    if (statsEl) {
        const presetLbl = (SCREEN_PRESETS[dto.quality]?.label) || dto.quality || 'HD';
        statsEl.textContent = amStreamer ? `👁 0/0 · ${presetLbl}` : `${presetLbl} · P2P`;
    }

    const stopBtn = document.getElementById('btn-ss-stop-hud');
    const canStop = amStreamer || (typeof canModerateRoom === 'function' && canModerateRoom());
    if (stopBtn) stopBtn.style.display = canStop ? 'inline-flex' : 'none';

    const reconnBtn = document.getElementById('btn-ss-reconn-hud');
    if (reconnBtn) reconnBtn.style.display = amStreamer ? 'none' : 'inline-flex';

    const viewerVolWrap = document.getElementById('ss-viewer-vol-wrap');
    if (viewerVolWrap) viewerVolWrap.style.display = amStreamer ? 'none' : 'inline-flex';

    const hostNote = document.getElementById('ss-host-preview-note');
    if (hostNote) hostNote.style.display = amStreamer ? 'inline-flex' : 'none';

    const subBar = document.getElementById('sub-bar');
    if (subBar) subBar.style.display = 'none';

    const syncNote = document.getElementById('last-sync-note');
    if (syncNote) syncNote.textContent = amStreamer ? 'Ви транслюєте вкладку' : `Стрім від ${dto.streamerName || 'хоста'}`;

    applyScreenVolume();
    if (amStreamer) updateScreenViewersBadge();
}

function hideScreenOverlay() {
    const overlay = document.getElementById('screen-stage-overlay');
    if (overlay) overlay.classList.remove('active');
    const unlockBtn = document.getElementById('screen-unlock-audio');
    if (unlockBtn) unlockBtn.style.display = 'none';
    setScreenStatusText('');
}

// Expose hooks for watch.html and watch-features.js
window.openScreenShareModal = openScreenShareModal;
window.closeScreenShareModal = closeScreenShareModal;
window.startTabScreenShare = startTabScreenShare;
window.stopTabScreenShare = stopTabScreenShare;
window.cleanupScreenShareLocal = cleanupScreenShareLocal;
window.updateScreenShareButtonUI = updateScreenShareButtonUI;
window.handleRoomStateScreenShare = handleRoomStateScreenShare;
window.handleScreenShareStarted = handleScreenShareStarted;
window.handleScreenShareStopped = handleScreenShareStopped;
window.handleScreenViewersList = handleScreenViewersList;
window.handleScreenViewerJoined = handleScreenViewerJoined;
window.handleScreenViewerLeft = handleScreenViewerLeft;
window.handleScreenSignal = handleScreenSignal;
window.reconnectScreenShareViewer = reconnectScreenShareViewer;
window.onScreenVolumeInput = onScreenVolumeInput;
window.toggleScreenViewerMute = toggleScreenViewerMute;
window.unlockScreenViewerAudio = unlockScreenViewerAudio;
window.toggleScreenFullscreen = toggleScreenFullscreen;
window.toggleScreenPip = toggleScreenPip;
window.setScreenStreamDucking = setScreenStreamDucking;
