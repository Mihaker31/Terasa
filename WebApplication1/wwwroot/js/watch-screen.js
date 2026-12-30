// @ts-nocheck
// Terasa Watch Together — Live WebRTC Screen / Tab Stream Module (HD 1080p + Auto-Hide Fullscreen HUD + Floating Reactions PiP)

const SCREEN_PRESETS = {
    '720p30':  { width: 1280, height: 720,  frameRate: 30, maxBitrate: 3_500_000,  startKbps: 2200, maxKbps: 4000,  label: '720p · 30 fps' },
    '1080p30': { width: 1920, height: 1080, frameRate: 30, maxBitrate: 8_500_000,  startKbps: 5000, maxKbps: 10000, label: '1080p · 30 fps' },
    '1080p60': { width: 1920, height: 1080, frameRate: 60, maxBitrate: 12_000_000, startKbps: 7000, maxKbps: 14000, label: '1080p · 60 fps' }
};

let screenShareState = null;
let isLocalScreenStreaming = false;
let localScreenStream = null;
let localScreenQuality = '1080p30';
let screenStarting = false;
let lowCaptureResWarned = false;

// Star topology: streamer maintains one RTCPeerConnection per viewer
const screenStreamerPeers = {};    // viewerConnId -> { pc, username, iceQueue, iceRestarted, prevBytes, prevTs }

// Viewer maintains one RTCPeerConnection to active streamer
let screenViewerPc = null;
let screenViewerStreamerId = null;
let screenViewerIceQueue = [];
let screenRemoteStream = null;
let screenViewerPrevBytes = 0;
let screenViewerPrevTs = 0;
let screenStatsTimer = null;
let screenDuckFactor = 1.0;

// Auto-hide HUD timer & floating reactions PiP window
let screenHudIdleTimer = null;
let screenHudHoveringControls = false;
let reactionPipWin = null;
const reactionPipRecentChat = [];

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

// Prefer hardware-accelerated H.264 (NVENC/QuickSync) -> VP9 -> AV1 over blurry software VP8
function preferHighQualityVideoCodecs(pc) {
    try {
        if (typeof RTCRtpSender === 'undefined' || typeof RTCRtpSender.getCapabilities !== 'function') return;
        const caps = RTCRtpSender.getCapabilities('video');
        if (!caps || !Array.isArray(caps.codecs) || !caps.codecs.length) return;

        const scoreCodec = (c) => {
            const mime = (c.mimeType || '').toLowerCase();
            const fmtp = (c.sdpFmtpLine || '').toLowerCase();
            if (mime === 'video/h264') {
                if (fmtp.includes('profile-level-id=6400')) return 100; // H264 High profile
                if (fmtp.includes('profile-level-id=42e0')) return 95;  // H264 Constrained Baseline
                return 90;
            }
            if (mime === 'video/vp9') return fmtp.includes('profile-id=0') ? 85 : 80;
            if (mime === 'video/av1') return 75;
            if (mime === 'video/vp8') return 30;
            return 10; // rtx / red / ulpfec
        };

        const videoCodecs = caps.codecs.filter(c => {
            const m = (c.mimeType || '').toLowerCase();
            return m === 'video/h264' || m === 'video/vp9' || m === 'video/av1' || m === 'video/vp8';
        });
        const auxCodecs = caps.codecs.filter(c => !videoCodecs.includes(c));
        videoCodecs.sort((a, b) => scoreCodec(b) - scoreCodec(a));
        const ordered = [...videoCodecs, ...auxCodecs];

        const transceivers = pc.getTransceivers ? pc.getTransceivers() : [];
        for (const tr of transceivers) {
            if (tr.sender?.track?.kind === 'video' && typeof tr.setCodecPreferences === 'function') {
                try { tr.setCodecPreferences(ordered); } catch { }
            }
        }
    } catch { }
}

// Tune SDP for both stereo 160kbps Opus audio and high-bitrate crisp 1080p video (fast ramp-up)
function tuneScreenSdp(sdp, qualityKey) {
    if (!sdp) return sdp;
    const preset = SCREEN_PRESETS[qualityKey] || SCREEN_PRESETS['1080p30'];

    // 1. Stereo Opus for clean movie audio
    let out = sdp.replace(/a=fmtp:(\d+)\s+([^\r\n]+)/g, (match, pt, params) => {
        if (!sdp.includes(`a=rtpmap:${pt} opus/`)) return match;
        let p = params;
        if (!p.includes('stereo=')) p += ';stereo=1';
        if (!p.includes('sprop-stereo=')) p += ';sprop-stereo=1';
        if (!p.includes('useinbandfec=')) p += ';useinbandfec=1';
        if (!p.includes('maxaveragebitrate=')) p += ';maxaveragebitrate=160000';
        return `a=fmtp:${pt} ${p}`;
    });

    // 2. Video section bandwidth hints (b=AS & Google WebRTC start/min/max bitrate)
    const sections = out.split(/\r?\nm=/);
    for (let i = 1; i < sections.length; i++) {
        if (!sections[i].startsWith('video ')) continue;
        let vSec = sections[i];

        // Remove any old b=AS / b=TIAS and add explicit high cap
        vSec = vSec.replace(/\r?\nb=(?:AS|TIAS):\d+/g, '');
        vSec = vSec.replace(/(c=IN[^\r\n]+)/, `$1\r\nb=AS:${preset.maxKbps}`);

        // Add x-google bitrate hints on video codec fmtp lines (H264/VP9/AV1/VP8)
        const minKbps = Math.min(2500, Math.round(preset.startKbps * 0.55));
        const videoPts = new Set();
        const rtpmapRe = /a=rtpmap:(\d+)\s+(?:H264|VP9|AV1|VP8)\//gi;
        let m;
        while ((m = rtpmapRe.exec(vSec)) !== null) {
            videoPts.add(m[1]);
        }
        vSec = vSec.replace(/a=fmtp:(\d+)\s+([^\r\n]+)/g, (match, pt, params) => {
            if (!videoPts.has(pt)) return match;
            let p = params;
            if (!p.includes('x-google-start-bitrate=')) p += `;x-google-start-bitrate=${preset.startKbps}`;
            if (!p.includes('x-google-min-bitrate=')) p += `;x-google-min-bitrate=${minKbps}`;
            if (!p.includes('x-google-max-bitrate=')) p += `;x-google-max-bitrate=${preset.maxKbps}`;
            return `a=fmtp:${pt} ${p}`;
        });

        sections[i] = vSec;
    }

    return sections.join('\r\nm=');
}

function getEffectiveBitrateForViewerCount(qualityKey, viewerCount) {
    const preset = SCREEN_PRESETS[qualityKey] || SCREEN_PRESETS['1080p30'];
    const base = preset.maxBitrate;
    if (viewerCount >= 7) return Math.min(base, 3_500_000);
    if (viewerCount >= 4) return Math.min(base, 5_500_000);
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
            params.encodings[0].scaleResolutionDownBy = 1.0;
            try { params.encodings[0].priority = 'high'; } catch { }
            try { params.encodings[0].networkPriority = 'high'; } catch { }
            // Keep sharp 1080p resolution instead of letting Chrome drop to 540p/720p
            params.degradationPreference = 'maintain-resolution';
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
    lowCaptureResWarned = false;
    if (startBtn) { startBtn.disabled = true; startBtn.textContent = '⏳ Оберіть вкладку...'; }

    try {
        const displayOpts = {
            video: {
                width: { ideal: preset.width, max: 1920 },
                height: { ideal: preset.height, max: 1080 },
                frameRate: { ideal: preset.frameRate, max: preset.frameRate },
                cursor: 'never',
                resizeMode: 'none'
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
        // IMPORTANT: do NOT force contentHint='motion' (in Chromium it overrides degradationPreference and downscales 1080p!)
        if ('contentHint' in videoTrack) {
            try { videoTrack.contentHint = ''; } catch { }
        }

        // Check actual captured viewport dimensions
        try {
            const st = videoTrack.getSettings ? videoTrack.getSettings() : null;
            if (st && st.width && st.width < 1280 && qualityKey.startsWith('1080')) {
                lowCaptureResWarned = true;
                showToast(`⚠️ Захоплено вікно ${st.width}×${st.height}. Розгорніть вікно з фільмом на весь екран для чесних 1080p!`, 'warning');
            }
        } catch { }

        const audioTracks = stream.getAudioTracks();
        const hasAudio = audioTracks.length > 0;
        if (wantAudio && !hasAudio) {
            showToast('⚠️ Вкладку захоплено без звуку! Обирайте саме «Вкладка Chrome/Edge» і ставте галочку «Поділитися звуком вкладки».', 'warning');
        }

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
        showToast(`📺 Трансляцію «${title}» запущено! Дивіться прямо тут через ⛶ (На весь екран), щоб бачити реакції без панелей браузера.`, 'success');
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
    if (screenHudIdleTimer) {
        clearTimeout(screenHudIdleTimer);
        screenHudIdleTimer = null;
    }

    closeReactionsOverlayPip();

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
    screenViewerPrevBytes = 0;
    screenViewerPrevTs = 0;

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

    if (screenStreamerPeers[viewerConnId]) {
        closeStreamerPeer(viewerConnId);
    }

    const pc = new RTCPeerConnection(getScreenIceConfig());
    const peerState = {
        pc,
        username: viewerUsername || 'Глядач',
        iceQueue: [],
        iceRestarted: false,
        prevBytes: 0,
        prevTs: 0
    };
    screenStreamerPeers[viewerConnId] = peerState;
    updateScreenViewersBadge();

    localScreenStream.getTracks().forEach(track => {
        pc.addTrack(track, localScreenStream);
    });

    preferHighQualityVideoCodecs(pc);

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
                        offer.sdp = tuneScreenSdp(offer.sdp, localScreenQuality);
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
        offer.sdp = tuneScreenSdp(offer.sdp, localScreenQuality);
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

        const qKey = screenShareState?.quality || '1080p30';
        const answer = await pc.createAnswer();
        answer.sdp = tuneScreenSdp(answer.sdp, qKey);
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

// === SIGNALR EVENT HANDLERS ===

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

// === AUTO-HIDE HUD FOR TRUE CINEMA FULLSCREEN ===

function showScreenHudTemporarily() {
    const overlay = document.getElementById('screen-stage-overlay');
    if (!overlay || !overlay.classList.contains('active')) return;
    overlay.classList.remove('hud-idle');

    if (screenHudIdleTimer) clearTimeout(screenHudIdleTimer);
    if (screenHudHoveringControls) return;

    screenHudIdleTimer = setTimeout(() => {
        if (overlay.classList.contains('active') && !screenHudHoveringControls) {
            overlay.classList.add('hud-idle');
        }
    }, 2600);
}

function initScreenHudInteractions() {
    const overlay = document.getElementById('screen-stage-overlay');
    const vid = document.getElementById('screen-video-el');
    if (!overlay || overlay.dataset.hudWired === '1') return;
    overlay.dataset.hudWired = '1';

    const box = document.getElementById('video-box') || overlay;
    box.addEventListener('mousemove', showScreenHudTemporarily);
    box.addEventListener('touchstart', showScreenHudTemporarily, { passive: true });
    box.addEventListener('mouseleave', () => {
        screenHudHoveringControls = false;
        if (overlay.classList.contains('active')) {
            if (screenHudIdleTimer) clearTimeout(screenHudIdleTimer);
            screenHudIdleTimer = setTimeout(() => overlay.classList.add('hud-idle'), 800);
        }
    });

    overlay.querySelectorAll('.screen-hud-top, .screen-hud-bottom').forEach(bar => {
        bar.addEventListener('mouseenter', () => {
            screenHudHoveringControls = true;
            overlay.classList.remove('hud-idle');
            if (screenHudIdleTimer) clearTimeout(screenHudIdleTimer);
        });
        bar.addEventListener('mouseleave', () => {
            screenHudHoveringControls = false;
            showScreenHudTemporarily();
        });
    });

    if (vid) {
        vid.addEventListener('dblclick', () => toggleScreenFullscreen());
    }

    document.addEventListener('fullscreenchange', () => {
        const isFs = !!document.fullscreenElement;
        const fsBtn = document.getElementById('btn-ss-fullscreen');
        if (fsBtn) {
            fsBtn.textContent = isFs ? '✕ Вийти' : (isLocalScreenStreaming ? '⛶ Дивитись на весь екран' : '⛶');
        }
        showScreenHudTemporarily();
    });
}

// === FLOATING REACTIONS & CHAT MINI-WINDOW (Document PiP over any tab!) ===

function closeReactionsOverlayPip() {
    if (reactionPipWin) {
        try { reactionPipWin.close(); } catch { }
        reactionPipWin = null;
    }
    const btn = document.getElementById('btn-ss-react-pip');
    if (btn) btn.className = 'd-btn-outline screen-hud-btn';
}

async function toggleReactionsOverlayPip() {
    if (reactionPipWin && !reactionPipWin.closed) {
        closeReactionsOverlayPip();
        return;
    }
    if (!('documentPictureInPicture' in window)) {
        showToast('Плаваючий віджет реакцій підтримується у Chrome та Edge на ПК. Натисніть ⛶, щоб дивитися на весь екран прямо в Terasa з реакціями!', 'info');
        return;
    }

    try {
        const pip = await window.documentPictureInPicture.requestWindow({
            width: 310,
            height: 230
        });
        reactionPipWin = pip;
        pip.document.title = 'Terasa · Реакції і чат';
        pip.document.body.style.cssText = 'margin:0;background:#111118;color:#f4f4f5;font-family:Inter,system-ui,sans-serif;display:flex;flex-direction:column;height:100vh;overflow:hidden;';

        pip.document.body.innerHTML = `
            <div style="padding:7px 10px;background:#181822;border-bottom:1px solid #2b2b3a;display:flex;justify-content:space-between;align-items:center;gap:6px;">
                <span style="font-size:12px;font-weight:700;color:#fda4af;">📺 LIVE · Реакції та чат</span>
                <span id="rpip-stats" style="font-size:11px;color:#a1a1aa;"></span>
            </div>
            <div id="rpip-reacts" style="min-height:46px;padding:6px 10px;display:flex;align-items:center;gap:6px;flex-wrap:wrap;border-bottom:1px solid #232332;background:#14141d;font-size:22px;">
                <span style="font-size:11.5px;color:#71717a;">Очікування реакцій глядачів...</span>
            </div>
            <div id="rpip-chat" style="flex:1;overflow-y:auto;padding:8px 10px;display:flex;flex-direction:column;gap:5px;font-size:12px;"></div>
        `;

        // Populate recent chat
        const chatBox = pip.document.getElementById('rpip-chat');
        if (chatBox && reactionPipRecentChat.length) {
            reactionPipRecentChat.slice(-6).forEach(m => appendChatToReactionPip(m));
        }
        updateReactionPipStats();

        pip.addEventListener('pagehide', () => {
            reactionPipWin = null;
            const b = document.getElementById('btn-ss-react-pip');
            if (b) b.className = 'd-btn-outline screen-hud-btn';
        });

        const btn = document.getElementById('btn-ss-react-pip');
        if (btn) btn.className = 'd-btn-green screen-hud-btn';
        showToast('📌 Міні-вікно реакцій закріплено поверх усіх вкладок!', 'success');
    } catch {
        showToast('Не вдалося відкрити міні-вікно реакцій.', 'warning');
    }
}

function updateReactionPipStats() {
    if (!reactionPipWin || reactionPipWin.closed) return;
    const el = reactionPipWin.document.getElementById('rpip-stats');
    const src = document.getElementById('screen-stats-pill');
    if (el && src) el.textContent = src.textContent || '';
}

function appendChatToReactionPip(m) {
    if (!reactionPipWin || reactionPipWin.closed || !m) return;
    const box = reactionPipWin.document.getElementById('rpip-chat');
    if (!box) return;
    const row = reactionPipWin.document.createElement('div');
    row.style.cssText = m.isSystem
        ? 'color:#71717a;font-size:11px;'
        : 'background:#1c1c27;padding:5px 7px;border-radius:6px;line-height:1.35;word-break:break-word;';
    if (m.isSystem) {
        row.textContent = `${m.time || ''} • ${m.text || ''}`;
    } else {
        const strong = reactionPipWin.document.createElement('strong');
        strong.style.color = '#fda4af';
        strong.textContent = (m.sender || 'Гість') + ': ';
        const span = reactionPipWin.document.createElement('span');
        span.textContent = m.text || '';
        row.appendChild(strong);
        row.appendChild(span);
    }
    box.appendChild(row);
    while (box.children.length > 25) box.firstChild.remove();
    box.scrollTop = box.scrollHeight;
}

function onScreenReactionReceived(r) {
    if (!r || !r.emoji) return;
    if (reactionPipWin && !reactionPipWin.closed) {
        const strip = reactionPipWin.document.getElementById('rpip-reacts');
        if (strip) {
            if (strip.firstElementChild && strip.firstElementChild.tagName === 'SPAN' && strip.textContent.includes('Очікування')) {
                strip.innerHTML = '';
            }
            const chip = reactionPipWin.document.createElement('span');
            chip.style.cssText = 'display:inline-flex;align-items:center;gap:3px;padding:2px 7px;border-radius:99px;background:rgba(225,29,72,0.18);border:1px solid rgba(225,29,72,0.45);font-size:15px;';
            chip.textContent = r.sender ? `${r.emoji} ${r.sender}` : r.emoji;
            strip.prepend(chip);
            while (strip.children.length > 6) strip.lastChild.remove();
            setTimeout(() => { try { chip.style.opacity = '0.55'; } catch { } }, 4500);
        }
    }
}

function onScreenChatReceived(m) {
    if (!m) return;
    reactionPipRecentChat.push(m);
    if (reactionPipRecentChat.length > 25) reactionPipRecentChat.shift();
    appendChatToReactionPip(m);

    // Show subtle floating chat toast inside #video-box when watching in True Fullscreen
    const fsLayer = document.getElementById('fs-chat-overlay');
    if (fsLayer && !m.isSystem && document.fullscreenElement) {
        const toast = document.createElement('div');
        toast.className = 'fs-chat-toast';
        toast.innerHTML = `<strong>${escapeHtml(m.sender || 'Гість')}:</strong> ${escapeHtml(m.text || '')}`;
        fsLayer.appendChild(toast);
        while (fsLayer.children.length > 4) fsLayer.firstChild.remove();
        setTimeout(() => {
            toast.style.opacity = '0';
            setTimeout(() => toast.remove(), 300);
        }, 5500);
    }
}

// === VIDEO ELEMENT, VOLUME, DUCKING & STATS ===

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
        showScreenHudTemporarily();
        return;
    }

    applyScreenVolume();
    const playPromise = vid.play();
    if (playPromise && typeof playPromise.catch === 'function') {
        playPromise.then(() => {
            if (unlockBtn) unlockBtn.style.display = 'none';
            setScreenStatusText('');
            showScreenHudTemporarily();
        }).catch(() => {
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

function updateScreenViewersBadge(extraText = '') {
    const el = document.getElementById('screen-stats-pill');
    if (!el) return;
    if (isLocalScreenStreaming) {
        const connected = Object.values(screenStreamerPeers).filter(p => {
            const st = p?.pc?.iceConnectionState;
            return st === 'connected' || st === 'completed';
        }).length;
        const total = Object.keys(screenStreamerPeers).length;
        const presetLbl = extraText || (SCREEN_PRESETS[localScreenQuality]?.label) || localScreenQuality;
        el.textContent = `👁 ${connected}/${total} · ${presetLbl}`;
        updateReactionPipStats();
    }
}

async function collectPeerVideoMetrics(pc, prevBytes, prevTs, isOutbound) {
    try {
        const stats = await pc.getStats();
        let targetReport = null;
        const codecs = {};

        stats.forEach(r => {
            if (r.type === 'codec' && r.id) codecs[r.id] = r;
            if (isOutbound && r.type === 'outbound-rtp' && r.kind === 'video') targetReport = r;
            if (!isOutbound && r.type === 'inbound-rtp' && r.kind === 'video') targetReport = r;
        });

        if (!targetReport) return null;
        const bytes = isOutbound ? (targetReport.bytesSent || 0) : (targetReport.bytesReceived || 0);
        const ts = targetReport.timestamp || Date.now();
        let mbps = 0;
        if (prevTs > 0 && ts > prevTs && bytes >= prevBytes) {
            mbps = ((bytes - prevBytes) * 8) / ((ts - prevTs) * 1000);
        }

        const codecObj = targetReport.codecId ? codecs[targetReport.codecId] : null;
        const codecName = codecObj?.mimeType ? codecObj.mimeType.replace(/^video\//i, '').toUpperCase() : '';
        return {
            width: targetReport.frameWidth || 0,
            height: targetReport.frameHeight || 0,
            fps: Math.round(targetReport.framesPerSecond || 0),
            mbps,
            codec: codecName,
            bytes,
            ts
        };
    } catch {
        return null;
    }
}

function startScreenStatsLoop() {
    if (screenStatsTimer) clearInterval(screenStatsTimer);
    screenStatsTimer = setInterval(async () => {
        if (isLocalScreenStreaming) {
            const firstPeer = Object.values(screenStreamerPeers).find(p =>
                p?.pc && (p.pc.iceConnectionState === 'connected' || p.pc.iceConnectionState === 'completed')
            );
            if (firstPeer) {
                const m = await collectPeerVideoMetrics(firstPeer.pc, firstPeer.prevBytes, firstPeer.prevTs, true);
                if (m) {
                    firstPeer.prevBytes = m.bytes;
                    firstPeer.prevTs = m.ts;
                    const parts = [];
                    if (m.width > 0 && m.height > 0) parts.push(`${m.width}×${m.height}`);
                    if (m.fps > 0) parts.push(`${m.fps}fps`);
                    if (m.mbps > 0.05) parts.push(`${m.mbps.toFixed(1)} Mbps`);
                    if (m.codec) parts.push(m.codec);
                    updateScreenViewersBadge(parts.join(' · '));

                    if (!lowCaptureResWarned && m.width > 0 && m.width < 1280 && localScreenQuality.startsWith('1080')) {
                        lowCaptureResWarned = true;
                        showToast(`⚠️ Зараз передається ${m.width}×${m.height}. Розгорніть вікно з фільмом на весь екран браузера для 1920×1080.`, 'warning');
                    }
                    return;
                }
            }
            updateScreenViewersBadge();
            return;
        }

        const el = document.getElementById('screen-stats-pill');
        if (!el) return;
        if (screenViewerPc) {
            const m = await collectPeerVideoMetrics(screenViewerPc, screenViewerPrevBytes, screenViewerPrevTs, false);
            if (m) {
                screenViewerPrevBytes = m.bytes;
                screenViewerPrevTs = m.ts;
                const parts = [];
                if (m.width > 0 && m.height > 0) parts.push(`${m.width}×${m.height}`);
                if (m.fps > 0) parts.push(`${m.fps}fps`);
                if (m.mbps > 0.05) parts.push(`${m.mbps.toFixed(1)} Mbps`);
                if (m.codec) parts.push(m.codec);
                if (parts.length) {
                    el.textContent = parts.join(' · ');
                    return;
                }
            }
        }
        const vid = document.getElementById('screen-video-el');
        if (vid && vid.videoWidth > 0 && vid.videoHeight > 0) {
            el.textContent = `${vid.videoWidth}×${vid.videoHeight} · P2P`;
        }
    }, 2000);
}

function renderScreenOverlay(dto, amStreamer) {
    initScreenHudInteractions();
    const overlay = document.getElementById('screen-stage-overlay');
    if (!overlay) return;

    overlay.classList.add('active');
    overlay.classList.remove('hud-idle');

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

    const reactPipBtn = document.getElementById('btn-ss-react-pip');
    if (reactPipBtn) reactPipBtn.style.display = (amStreamer && 'documentPictureInPicture' in window) ? 'inline-flex' : 'none';

    const viewerVolWrap = document.getElementById('ss-viewer-vol-wrap');
    if (viewerVolWrap) viewerVolWrap.style.display = amStreamer ? 'none' : 'inline-flex';

    const hostNote = document.getElementById('ss-host-preview-note');
    if (hostNote) hostNote.style.display = amStreamer ? 'inline-flex' : 'none';

    const fsBtn = document.getElementById('btn-ss-fullscreen');
    if (fsBtn) {
        fsBtn.className = amStreamer ? 'd-btn-accent screen-hud-btn' : 'd-btn-outline screen-hud-btn';
        fsBtn.textContent = document.fullscreenElement ? '✕ Вийти' : (amStreamer ? '⛶ Дивитись на весь екран' : '⛶');
    }

    const subBar = document.getElementById('sub-bar');
    if (subBar) subBar.style.display = 'none';

    const syncNote = document.getElementById('last-sync-note');
    if (syncNote) syncNote.textContent = amStreamer ? 'Ви транслюєте вкладку (натисніть ⛶ для повного екрана)' : `Стрім від ${dto.streamerName || 'хоста'}`;

    applyScreenVolume();
    if (amStreamer) updateScreenViewersBadge();
    showScreenHudTemporarily();
}

function hideScreenOverlay() {
    const overlay = document.getElementById('screen-stage-overlay');
    if (overlay) {
        overlay.classList.remove('active');
        overlay.classList.remove('hud-idle');
    }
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
window.toggleReactionsOverlayPip = toggleReactionsOverlayPip;
window.onScreenReactionReceived = onScreenReactionReceived;
window.onScreenChatReceived = onScreenChatReceived;
window.setScreenStreamDucking = setScreenStreamDucking;
