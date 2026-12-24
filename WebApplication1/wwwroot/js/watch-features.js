// @ts-nocheck
// Terasa Watch Together — Auto-Ducking, Movie Tinder Roulette, Shared Moments, Summary Card & Document PiP

// ============================================================
// AUTO-DUCKING ENGINE (Whisper Mode — Smooth Volume Lowering)
// ============================================================
let duckAnimRaf = null;
let duckCurrentNorm = null;

function toggleAutoDucking() {
    autoDuckEnabled = !autoDuckEnabled;
    saveTerasaSettings({ autoDucking: autoDuckEnabled });
    if (!autoDuckEnabled) restoreDuckingImmediate();
    if (typeof updateVoiceButtons === 'function') updateVoiceButtons();
    showToast(autoDuckEnabled ? 'Авто-приглушення фільму увімкнено' : 'Авто-приглушення вимкнено', 'info');
}

function getCurrentMediaNormVolume() {
    if (htmlVideo && Number.isFinite(htmlVideo.volume)) return htmlVideo.volume;
    if (ytPlayer && typeof ytPlayer.getVolume === 'function') {
        const yv = Number(ytPlayer.getVolume());
        if (Number.isFinite(yv)) return yv / 100;
    }
    return 1.0;
}

function applyRawMediaVolume(norm) {
    const v = Math.max(0, Math.min(1, norm));
    duckCurrentNorm = v;
    if (htmlVideo) {
        try { htmlVideo.volume = v; } catch { }
    }
    if (ytPlayer && typeof ytPlayer.setVolume === 'function') {
        try { ytPlayer.setVolume(Math.round(v * 100)); } catch { }
    }
}

function setMediaVolumeSmooth(targetNorm, durationMs = 180) {
    const target = Math.max(0, Math.min(1, targetNorm));
    if (duckAnimRaf) {
        cancelAnimationFrame(duckAnimRaf);
        duckAnimRaf = null;
    }
    const startVal = duckCurrentNorm !== null ? duckCurrentNorm : getCurrentMediaNormVolume();
    if (durationMs <= 0 || Math.abs(target - startVal) < 0.01) {
        applyRawMediaVolume(target);
        return;
    }
    const startTs = performance.now();
    const tick = (now) => {
        const progress = Math.min(1, (now - startTs) / durationMs);
        const eased = 1 - Math.pow(1 - progress, 2);
        applyRawMediaVolume(startVal + (target - startVal) * eased);
        if (progress < 1) {
            duckAnimRaf = requestAnimationFrame(tick);
        } else {
            duckAnimRaf = null;
        }
    };
    duckAnimRaf = requestAnimationFrame(tick);
}

function updateAutoDucking(someoneSpeaking) {
    if (!autoDuckEnabled || !inVoice) {
        if (isDucked) restoreDuckingImmediate();
        return;
    }
    const pill = document.getElementById('duck-pill');
    if (someoneSpeaking) {
        if (duckReleaseTimer) { clearTimeout(duckReleaseTimer); duckReleaseTimer = null; }
        if (!isDucked) {
            // Always capture the user's real current volume before ducking (even if <= 35%)
            if (htmlVideo && Number.isFinite(htmlVideo.volume)) {
                duckBaselineHtmlVol = htmlVideo.volume;
            }
            if (ytPlayer && typeof ytPlayer.getVolume === 'function') {
                const yv = Number(ytPlayer.getVolume());
                if (Number.isFinite(yv)) duckBaselineYtVol = yv;
            }
            const baseNorm = htmlVideo ? duckBaselineHtmlVol : (duckBaselineYtVol / 100);
            isDucked = true;
            setMediaVolumeSmooth(Math.min(baseNorm, Math.max(0.05, baseNorm * 0.3)), 160);
            if (pill) pill.classList.add('active');
        }
    } else if (isDucked && !duckReleaseTimer) {
        duckReleaseTimer = setTimeout(() => {
            duckReleaseTimer = null;
            restoreDuckingSmooth();
        }, 750);
    }
}

function restoreDuckingSmooth() {
    if (duckReleaseTimer) { clearTimeout(duckReleaseTimer); duckReleaseTimer = null; }
    if (isDucked) {
        isDucked = false;
        const target = htmlVideo
            ? Math.max(0, Math.min(1, duckBaselineHtmlVol))
            : Math.max(0, Math.min(1, duckBaselineYtVol / 100));
        setMediaVolumeSmooth(target, 260);
    }
    const pill = document.getElementById('duck-pill');
    if (pill) pill.classList.remove('active');
}

function restoreDuckingImmediate() {
    if (duckReleaseTimer) { clearTimeout(duckReleaseTimer); duckReleaseTimer = null; }
    if (duckAnimRaf) { cancelAnimationFrame(duckAnimRaf); duckAnimRaf = null; }
    if (isDucked) {
        isDucked = false;
        if (htmlVideo) {
            try { htmlVideo.volume = Math.max(0, Math.min(1, duckBaselineHtmlVol)); } catch { }
        }
        if (ytPlayer && typeof ytPlayer.setVolume === 'function') {
            try { ytPlayer.setVolume(Math.max(0, Math.min(100, Math.round(duckBaselineYtVol)))); } catch { }
        }
    }
    duckCurrentNorm = null;
    const pill = document.getElementById('duck-pill');
    if (pill) pill.classList.remove('active');
}

// ============================================================
// MOVIE TINDER / BLIND ROULETTE
// ============================================================
let rlAddingBusy = false;

function openRouletteModal() {
    if (!currentRoom) {
        showToast('Спочатку увійдіть у кімнату', 'warning');
        return;
    }
    const bg = document.getElementById('roulette-bg');
    if (bg) bg.classList.add('open');
    renderRoulette(roomRoulette);
}

function closeRouletteModal() {
    const bg = document.getElementById('roulette-bg');
    if (bg) bg.classList.remove('open');
}

function setRlSource(src, btn) {
    rlSourceType = src;
    document.querySelectorAll('#rl-src-tabs .src-tab').forEach(b => b.classList.remove('active'));
    if (btn) btn.classList.add('active');
    const urlWrap = document.getElementById('rl-url-wrap');
    const catWrap = document.getElementById('rl-cat-wrap');
    const urlInp = document.getElementById('rl-url');
    if (urlWrap) urlWrap.style.display = src === 'catalog' ? 'none' : 'block';
    if (catWrap) catWrap.style.display = src === 'catalog' ? 'block' : 'none';
    if (urlInp) {
        urlInp.placeholder = src === 'youtube'
            ? 'https://www.youtube.com/watch?v=...'
            : 'https://.../movie.mp4 або .m3u8';
    }
}

async function addRouletteItem() {
    if (!conn || !currentRoom || rlAddingBusy) return;
    let src = rlSourceType, mid = null, title = '', url = '';

    if (src === 'catalog') {
        mid = parseInt(document.getElementById('rl-cat-sel')?.value || '', 10) || null;
        const m = catalogMedia.find(x => x.id === mid);
        if (!m) return showToast('Оберіть фільм із Кінозалу', 'warning');
        title = m.title;
        const defTr = (m.audioTracks || []).find(a => a.trackKind === 'VideoDub' && a.isDefault)
                   || (m.audioTracks || []).find(a => a.trackKind === 'VideoDub');
        url = defTr ? defTr.streamUrl : (m.streamUrl || '');
        if (!url) return showToast('У цього фільму ще немає відеопотоку', 'warning');
    } else {
        const rawUrl = (document.getElementById('rl-url')?.value || '').trim();
        const rawTitle = (document.getElementById('rl-title')?.value || '').trim();
        if (!rawUrl) return showToast('Вставте посилання на відео', 'warning');
        if (!/^https?:\/\//i.test(rawUrl)) {
            return showToast('Посилання має починатися з http:// або https://', 'warning');
        }
        if (src === 'youtube' && typeof extractYouTubeId === 'function' && !extractYouTubeId(rawUrl)) {
            return showToast('Некоректне посилання на YouTube', 'warning');
        }

        rlAddingBusy = true;
        try {
            if (typeof resolveSmartVideoInput === 'function') {
                const resolved = await resolveSmartVideoInput(rawUrl, rawTitle, src);
                if (!resolved?.ok) return;
                src = resolved.sourceType || src;
                url = resolved.resolvedUrl || rawUrl;
                title = resolved.title || rawTitle || 'Варіант відео';
            } else {
                url = rawUrl;
                title = rawTitle || 'Варіант відео';
            }
        } finally {
            rlAddingBusy = false;
        }
    }

    conn.invoke('AddRouletteCandidate', currentRoom.code, src, mid, title, url).catch(() => {});
    const tEl = document.getElementById('rl-title');
    const uEl = document.getElementById('rl-url');
    if (tEl) tEl.value = '';
    if (uEl) uEl.value = '';
}

function removeRouletteItem(id) {
    if (conn && currentRoom) conn.invoke('RemoveRouletteCandidate', currentRoom.code, id).catch(() => {});
}

function startRouletteSwipe() {
    if (conn && currentRoom) conn.invoke('StartRouletteSwipe', currentRoom.code).catch(() => {});
}

function castSwipe(id, liked) {
    if (conn && currentRoom) conn.invoke('CastRouletteSwipe', currentRoom.code, id, !!liked).catch(() => {});
}

function resetRoulette(clearAll) {
    if (clearAll && (roomRoulette?.candidates?.length || 0) > 0) {
        if (!confirm('Очистити всі варіанти в рулетці?')) return;
    }
    if (conn && currentRoom) conn.invoke('ResetRoulette', currentRoom.code, !!clearAll).catch(() => {});
}

function playRouletteWinner() {
    if (conn && currentRoom) {
        conn.invoke('PlayRouletteWinner', currentRoom.code).catch(() => {});
        closeRouletteModal();
    }
}

function renderRoulette(r) {
    roomRoulette = r || { phase: 'lobby', winnerId: '', exactMatch: false, participantsCount: 1, candidates: [] };
    const cands = roomRoulette.candidates || [];
    const badge = document.getElementById('rl-btn-badge');
    if (badge) {
        badge.textContent = roomRoulette.phase === 'swiping' ? '🔥' : (cands.length > 0 ? `(${cands.length})` : '');
    }

    const pLobby = document.getElementById('rl-phase-lobby');
    const pSwipe = document.getElementById('rl-phase-swipe');
    const pResult = document.getElementById('rl-phase-result');
    if (!pLobby || !pSwipe || !pResult) return;

    pLobby.style.display = roomRoulette.phase === 'lobby' ? 'block' : 'none';
    pSwipe.style.display = roomRoulette.phase === 'swiping' ? 'block' : 'none';
    pResult.style.display = roomRoulette.phase === 'result' ? 'block' : 'none';

    const myUidNum = parseInt(uid, 10) || 0;

    if (roomRoulette.phase === 'lobby') {
        const listEl = document.getElementById('rl-list');
        if (listEl) {
            listEl.innerHTML = cands.map((c, idx) => `
                <div class="part-row">
                    <div style="min-width:0;">
                        <div style="font-weight:700;font-size:13px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;">${idx + 1}. ${escapeHtml(c.title)}</div>
                        <div style="font-size:11.5px;color:#a1a1aa;">Додав: ${escapeHtml(c.addedBy)} • ${escapeHtml(c.sourceType)}</div>
                    </div>
                    ${(isHost || c.addedByUserId === myUidNum) ? `<button type="button" class="d-btn-outline" style="padding:3px 8px;flex-shrink:0;" onclick="removeRouletteItem('${escapeJsArg(c.id)}')" title="Прибрати">×</button>` : ''}
                </div>`).join('') || '<div style="text-align:center;color:#a1a1aa;font-size:13px;padding:14px;">Варіантів поки немає. Додайте хоча б 2!</div>';
        }

        const sBtn = document.getElementById('rl-start-btn');
        const clBtn = document.getElementById('rl-clear-btn');
        if (sBtn) sBtn.style.display = canControlPlayer() ? 'block' : 'none';
        if (clBtn) clBtn.style.display = (canControlPlayer() && cands.length > 0) ? 'block' : 'none';
    } else if (roomRoulette.phase === 'swiping') {
        const remaining = cands.filter(c => !(c.likedBy || []).includes(myUidNum) && !(c.dislikedBy || []).includes(myUidNum));
        const doneCount = cands.length - remaining.length;
        const stage = document.getElementById('rl-swipe-stage');
        if (!stage) return;

        if (remaining.length > 0) {
            const cur = remaining[0];
            stage.innerHTML = `
                <div style="display:flex;justify-content:space-between;font-size:12px;color:#a1a1aa;margin-bottom:6px;">
                    <span>Сліпий свайп (інші не бачать ваш вибір)</span>
                    <span>${doneCount + 1} / ${cands.length}</span>
                </div>
                <div class="tinder-card">
                    <span class="pill pill-amber" style="margin-bottom:8px;">${escapeHtml(String(cur.sourceType || '').toUpperCase())}</span>
                    <h4>${escapeHtml(cur.title)}</h4>
                    <div style="font-size:12.5px;color:#a1a1aa;">Запропонував: ${escapeHtml(cur.addedBy)}</div>
                    <div class="tinder-actions">
                        <button type="button" class="tinder-no" onclick="castSwipe('${escapeJsArg(cur.id)}', false)">👎 Пропустити (←)</button>
                        <button type="button" class="tinder-yes" onclick="castSwipe('${escapeJsArg(cur.id)}', true)">❤️ Хочу! (→)</button>
                    </div>
                </div>`;
        } else {
            stage.innerHTML = `
                <div class="tinder-card">
                    <h4>Ви проголосували за всі ${cands.length} варіанти!</h4>
                    <div style="font-size:13px;color:#a1a1aa;margin-top:6px;">Чекаємо на решту учасників кімнати… Щойно буде 100% збіг або всі закінчать, з'явиться переможець.</div>
                    ${canControlPlayer() ? `<button type="button" class="d-btn-outline" style="margin-top:14px;" onclick="resetRoulette(false)">Повернутись до списку</button>` : ''}
                </div>`;
        }
    } else if (roomRoulette.phase === 'result') {
        const winner = cands.find(c => c.id === roomRoulette.winnerId) || cands[0];
        const ranked = [...cands].sort((a, b) => (b.likesCount || 0) - (a.likesCount || 0));
        const st = document.getElementById('rl-result-stage');
        if (!st) return;

        st.innerHTML = `
            <div class="tinder-card" style="border-color:#22c55e;">
                <div style="font-size:13px;font-weight:700;color:#4ade80;margin-bottom:6px;">
                    ${roomRoulette.exactMatch ? '💘 100% ЗБІГ УСІЄЇ КОМПАНІЇ!' : '🎲 ПЕРЕМОЖЕЦЬ РУЛЕТКИ'}
                </div>
                <h4>${escapeHtml(winner?.title || 'Переможець')}</h4>
                <div style="font-size:13px;color:#d4d4d8;margin-top:4px;">❤️ ${winner?.likesCount || 0} / ${roomRoulette.participantsCount || 1} (${winner?.matchPercent || 0}% збіг)</div>
                ${canControlPlayer() ? `
                    <div style="display:flex;gap:8px;margin-top:16px;justify-content:center;flex-wrap:wrap;">
                        <button type="button" class="d-btn-green" style="padding:10px 18px;" onclick="playRouletteWinner()">▶ Запустити переможця зараз</button>
                        <button type="button" class="d-btn-outline" onclick="resetRoulette(false)">Зіграти ще</button>
                    </div>` : ''}
            </div>
            <div style="font-size:12px;color:#a1a1aa;margin:10px 0 6px 0;">Усі результати:</div>
            ${ranked.map((c, i) => `
                <div class="part-row">
                    <span style="font-size:13px;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;">${i + 1}. ${escapeHtml(c.title)}</span>
                    <span style="font-size:12px;color:#4ade80;font-weight:700;flex-shrink:0;">❤️ ${c.likesCount || 0} (${c.matchPercent || 0}%)</span>
                </div>`).join('')}`;
    }
}

// Keyboard ArrowLeft / ArrowRight support during Movie Tinder swiping
document.addEventListener('keydown', (e) => {
    const bg = document.getElementById('roulette-bg');
    if (!bg || !bg.classList.contains('open') || roomRoulette.phase !== 'swiping') return;
    if (document.getElementById('cmdk-bg')?.classList.contains('open')) return;
    const tag = (document.activeElement?.tagName || '').toLowerCase();
    if (tag === 'input' || tag === 'textarea' || tag === 'select') return;

    const myUidNum = parseInt(uid, 10) || 0;
    const rem = (roomRoulette.candidates || []).filter(c => !(c.likedBy || []).includes(myUidNum) && !(c.dislikedBy || []).includes(myUidNum));
    if (!rem.length) return;
    if (e.key === 'ArrowLeft') { e.preventDefault(); castSwipe(rem[0].id, false); }
    else if (e.key === 'ArrowRight') { e.preventDefault(); castSwipe(rem[0].id, true); }
});

// ============================================================
// SHARED MOMENTS + POST-WATCH PNG SUMMARY CARD
// ============================================================
function getCurrentPlayerSec() {
    if (htmlVideo && Number.isFinite(htmlVideo.currentTime)) return htmlVideo.currentTime;
    if (ytPlayer && typeof ytPlayer.getCurrentTime === 'function') return ytPlayer.getCurrentTime() || 0;
    return currentRoom?.positionSeconds || 0;
}

function tryCaptureVideoFrame() {
    if (!htmlVideo || htmlVideo.readyState < 2 || !htmlVideo.videoWidth) return '';
    try {
        const c = document.createElement('canvas');
        c.width = 360;
        c.height = Math.max(140, Math.round(360 * (htmlVideo.videoHeight / htmlVideo.videoWidth)));
        const ctx = c.getContext('2d');
        ctx.drawImage(htmlVideo, 0, 0, c.width, c.height);
        const dataUrl = c.toDataURL('image/jpeg', 0.62);
        return dataUrl.length <= 80000 ? dataUrl : '';
    } catch {
        return ''; // Cross-origin video streams cannot be captured to canvas
    }
}

function isSafeMomentFrameUrl(url) {
    return typeof url === 'string' && /^data:image\/jpeg;base64,[A-Za-z0-9+/=]+$/i.test(url) && url.length <= 86000;
}

function openMomentModal() {
    if (!currentRoom) {
        showToast('Спочатку увійдіть у кімнату', 'warning');
        return;
    }
    momTimeSec = getCurrentPlayerSec();
    momFrameData = tryCaptureVideoFrame();
    const infoEl = document.getElementById('mom-time-info');
    if (infoEl) infoEl.textContent = `Таймкод: ${formatTime(momTimeSec)} • ${currentRoom?.videoTitle || ''}`;
    const img = document.getElementById('mom-frame-prev');
    if (img) {
        if (momFrameData) { img.src = momFrameData; img.style.display = 'block'; }
        else { img.removeAttribute('src'); img.style.display = 'none'; }
    }
    const capInp = document.getElementById('mom-caption');
    if (capInp) capInp.value = '';
    document.getElementById('moment-bg')?.classList.add('open');
    setTimeout(() => capInp?.focus(), 60);
}

function closeMomentModal() {
    document.getElementById('moment-bg')?.classList.remove('open');
}

function pickMomEmoji(em, btn) {
    momEmoji = em;
    document.querySelectorAll('.emoji-pick').forEach(b => b.classList.remove('active'));
    if (btn) btn.classList.add('active');
}

function submitMoment() {
    if (!conn || !currentRoom) return;
    const cap = (document.getElementById('mom-caption')?.value || '').trim() || 'Топ момент!';
    conn.invoke('SaveWatchMoment', currentRoom.code, momTimeSec, cap, momEmoji, momFrameData).catch(() => {});
    closeMomentModal();
    showToast('Момент збережено у стрічку кімнати!', 'success');
}

function deleteMoment(id) {
    if (conn && currentRoom) conn.invoke('DeleteWatchMoment', currentRoom.code, id).catch(() => {});
}

function renderMoments(list) {
    roomMoments = list || [];
    const cnt = document.getElementById('mom-cnt');
    if (cnt) cnt.textContent = roomMoments.length > 0 ? `(${roomMoments.length})` : '';
    const box = document.getElementById('moments-list');
    if (!box) return;
    if (!roomMoments.length) {
        box.innerHTML = '<div style="text-align:center;color:#a1a1aa;font-size:13px;padding:18px 10px;">Моментів ще немає.<br>Натисніть «📸 Момент» вище, щоб зберегти смішну або епічну сцену!</div>';
        return;
    }
    const myUidNum = parseInt(uid, 10) || 0;
    box.innerHTML = roomMoments.map(m => `
        <div class="moment-card">
            ${isSafeMomentFrameUrl(m.frameDataUrl) ? `<img src="${escapeHtml(m.frameDataUrl)}" alt="Кадр моменту">` : ''}
            <div style="display:flex;justify-content:space-between;align-items:center;gap:6px;">
                <button type="button" class="tc-link" onclick="jumpToTimecode(${Math.floor(m.timeSeconds || 0)})">▶ ${escapeHtml(m.timeLabel)}</button>
                <div style="display:flex;align-items:center;gap:6px;">
                    <span style="font-size:11px;color:#a1a1aa;">${escapeHtml(m.author)}</span>
                    ${(isHost || m.userId === myUidNum) ? `<button type="button" class="d-btn-outline" style="padding:1px 6px;font-size:11px;" onclick="deleteMoment('${escapeJsArg(m.id)}')" title="Видалити момент">×</button>` : ''}
                </div>
            </div>
            <div style="font-size:13px;color:#f4f4f5;word-break:break-word;">${escapeHtml(m.emoji)} ${escapeHtml(m.caption)}</div>
        </div>`).join('');
    if (document.getElementById('summary-bg')?.classList.contains('open')) drawSummaryCanvas();
}

function openSummaryModal() {
    if (!currentRoom) {
        showToast('Спочатку увійдіть у кімнату', 'warning');
        return;
    }
    const tEl = document.getElementById('sum-title');
    if (tEl) tEl.textContent = currentRoom?.videoTitle || 'Фільм';
    document.getElementById('summary-bg')?.classList.add('open');
    renderRatings(roomRatings);
    drawSummaryCanvas();
}

function closeSummaryModal() {
    document.getElementById('summary-bg')?.classList.remove('open');
}

function submitMyRating(score) {
    if (conn && currentRoom && conn.state === 'Connected') conn.invoke('SubmitRoomRating', currentRoom.code, score).catch(() => {});
}

function renderRatings(r) {
    roomRatings = r || { average: 0, count: 0, entries: [] };
    const myUidNum = parseInt(uid, 10) || 0;
    const myEntry = (roomRatings.entries || []).find(e => e.userId === myUidNum);
    const grid = document.getElementById('sum-score-grid');
    if (grid) {
        grid.innerHTML = Array.from({ length: 10 }, (_, i) => i + 1).map(n =>
            `<button type="button" class="score-btn ${myEntry?.score === n ? 'active' : ''}" onclick="submitMyRating(${n})">${n}</button>`
        ).join('');
    }
    const box = document.getElementById('sum-ratings-box');
    if (box) {
        if (!roomRatings.count) {
            box.innerHTML = '<span style="color:#a1a1aa;">Оцінок поки немає — оберіть бал від 1 до 10 вище!</span>';
        } else {
            box.innerHTML = `
                <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:6px;">
                    <strong>Середня оцінка компанії</strong>
                    <span style="font-size:17px;font-weight:700;color:#fbbf24;">★ ${roomRatings.average} / 10</span>
                </div>
                <div style="display:flex;gap:6px;flex-wrap:wrap;">
                    ${roomRatings.entries.map(e => `<span class="pill pill-gray" style="background:#262634;color:#e4e4e7;">${escapeHtml(e.username)}: <b>${e.score}/10</b></span>`).join('')}
                </div>`;
        }
    }
    if (document.getElementById('summary-bg')?.classList.contains('open')) drawSummaryCanvas();
}

function fitCanvasText(ctx, text, maxWidth) {
    const s = String(text || '');
    if (ctx.measureText(s).width <= maxWidth) return s;
    let lo = 0, hi = s.length;
    while (lo < hi) {
        const mid = Math.ceil((lo + hi) / 2);
        if (ctx.measureText(s.slice(0, mid) + '…').width <= maxWidth) lo = mid;
        else hi = mid - 1;
    }
    return lo > 0 ? s.slice(0, lo) + '…' : '…';
}

function wrapCanvasLines(ctx, text, maxWidth, maxLines = 2) {
    const words = String(text || '').trim().split(/\s+/).filter(Boolean);
    if (!words.length) return [''];
    const lines = [];
    let current = '';
    for (let i = 0; i < words.length; i++) {
        const candidate = current ? `${current} ${words[i]}` : words[i];
        if (ctx.measureText(candidate).width <= maxWidth) {
            current = candidate;
        } else {
            if (current) lines.push(current);
            if (lines.length === maxLines - 1) {
                const rest = words.slice(i).join(' ');
                lines.push(fitCanvasText(ctx, rest, maxWidth));
                return lines;
            }
            current = fitCanvasText(ctx, words[i], maxWidth);
        }
    }
    if (current) lines.push(current);
    return lines.slice(0, maxLines);
}

function drawSummaryCanvas() {
    const c = document.getElementById('summary-canvas');
    if (!c) return;
    const ctx = c.getContext('2d');
    if (!ctx) return;
    const W = c.width, H = c.height;
    const stubY = H - 205;
    const innerMaxW = W - 136;

    // Deep dark backdrop outside ticket notches
    ctx.fillStyle = '#09090d';
    ctx.fillRect(0, 0, W, H);

    // Ticket body with scalloped side cutouts (cinema ticket silhouette)
    ctx.save();
    ctx.beginPath();
    const r = 28, notchR = 26, pad = 22;
    ctx.moveTo(pad + r, pad);
    ctx.lineTo(W - pad - r, pad);
    ctx.quadraticCurveTo(W - pad, pad, W - pad, pad + r);
    ctx.lineTo(W - pad, stubY - notchR);
    ctx.arc(W - pad, stubY, notchR, -Math.PI / 2, Math.PI / 2, true);
    ctx.lineTo(W - pad, H - pad - r);
    ctx.quadraticCurveTo(W - pad, H - pad, W - pad - r, H - pad);
    ctx.lineTo(pad + r, H - pad);
    ctx.quadraticCurveTo(pad, H - pad, pad, H - pad - r);
    ctx.lineTo(pad, stubY + notchR);
    ctx.arc(pad, stubY, notchR, Math.PI / 2, -Math.PI / 2, true);
    ctx.lineTo(pad, pad + r);
    ctx.quadraticCurveTo(pad, pad, pad + r, pad);
    ctx.closePath();
    ctx.clip();

    // Rich cinema velvet gradient
    const bg = ctx.createLinearGradient(0, 0, W, H);
    bg.addColorStop(0, '#14141e');
    bg.addColorStop(0.5, '#1d1628');
    bg.addColorStop(1, '#121119');
    ctx.fillStyle = bg;
    ctx.fillRect(0, 0, W, H);

    // Crimson projector glow
    const glow = ctx.createRadialGradient(W * 0.82, 120, 20, W * 0.82, 120, 440);
    glow.addColorStop(0, 'rgba(225, 29, 72, 0.34)');
    glow.addColorStop(1, 'rgba(225, 29, 72, 0)');
    ctx.fillStyle = glow;
    ctx.fillRect(0, 0, W, H);

    // Top VIP ticket header ribbon
    ctx.fillStyle = 'rgba(225, 29, 72, 0.14)';
    ctx.fillRect(pad, pad, W - pad * 2, 74);
    ctx.fillStyle = '#e11d48';
    ctx.beginPath(); ctx.arc(68, 60, 8, 0, Math.PI * 2); ctx.fill();
    ctx.fillStyle = '#f4f4f5';
    ctx.font = '800 22px Inter, Arial, sans-serif';
    ctx.fillText('TERASA CINEMA TICKET · ADMIT ALL', 88, 68);

    const codeTag = `ROOM #${currentRoom?.code || 'VIP'}`;
    ctx.font = '700 20px Consolas, monospace';
    const codeW = ctx.measureText(codeTag).width;
    ctx.fillStyle = '#fda4af';
    ctx.fillText(codeTag, W - 64 - codeW, 67);

    // Movie Title
    ctx.fillStyle = '#ffffff';
    ctx.font = '800 42px Inter, Arial, sans-serif';
    const titleLines = wrapCanvasLines(ctx, currentRoom?.videoTitle || 'Спільний кіновечір', innerMaxW, 2);
    ctx.fillText(titleLines[0] || '', 68, 160);
    if (titleLines[1]) ctx.fillText(titleLines[1], 68, 212);

    ctx.fillStyle = '#a1a1aa';
    ctx.font = '500 20px Inter, Arial, sans-serif';
    const dateStr = new Date().toLocaleDateString('uk-UA');
    const roomMeta = fitCanvasText(ctx, `${dateStr}  •  Кімната: ${currentRoom?.name || ''}  •  Глядачів: ${roomParticipants.length}`, innerMaxW);
    ctx.fillText(roomMeta, 68, titleLines[1] ? 256 : 206);

    // Rating Box + Emotion Peak Badge
    const rTop = titleLines[1] ? 286 : 244;
    ctx.fillStyle = 'rgba(255,255,255,0.05)';
    ctx.fillRect(68, rTop, innerMaxW, 152);
    ctx.strokeStyle = 'rgba(255,255,255,0.12)';
    ctx.lineWidth = 2;
    ctx.strokeRect(68, rTop, innerMaxW, 152);

    ctx.fillStyle = '#fbbf24';
    ctx.font = '800 52px Inter, Arial, sans-serif';
    ctx.fillText(roomRatings.count > 0 ? `★ ${roomRatings.average} / 10` : '★ — / 10', 94, rTop + 72);

    // Peak emotion pill on right side of rating box
    const peak = typeof getEmotionPeakInfo === 'function' ? getEmotionPeakInfo() : null;
    if (peak) {
        const pTxt = `Пік: ${peak.emoji} ${formatTime(peak.timeSeconds)} (${peak.count}×)`;
        ctx.font = '700 18px Inter, Arial, sans-serif';
        const pw = ctx.measureText(pTxt).width + 26;
        ctx.fillStyle = 'rgba(225, 29, 72, 0.24)';
        ctx.fillRect(W - 94 - pw, rTop + 26, pw, 38);
        ctx.fillStyle = '#fecdd3';
        ctx.fillText(pTxt, W - 94 - pw + 13, rTop + 51);
    }

    ctx.fillStyle = '#d4d4d8';
    ctx.font = '500 20px Inter, Arial, sans-serif';
    const rLineRaw = roomRatings.count > 0
        ? roomRatings.entries.slice(0, 6).map(e => `${e.username}: ${e.score}/10`).join('   ·   ')
        : 'Оцініть фільм вище, щоб зафіксувати бал компанії на квитку';
    ctx.fillText(fitCanvasText(ctx, rLineRaw, innerMaxW - 52), 94, rTop + 122);

    // Top Moments Section
    let y = rTop + 196;
    ctx.fillStyle = '#fda4af';
    ctx.font = '700 21px Inter, Arial, sans-serif';
    ctx.fillText(`ТОП-МОМЕНТИ ВЕЧОРА (${roomMoments.length})`, 68, y);
    y += 22;

    const topMoms = roomMoments.slice(0, 3);
    if (!topMoms.length) {
        ctx.fillStyle = '#9ca3af';
        ctx.font = '500 20px Inter, Arial, sans-serif';
        ctx.fillText(fitCanvasText(ctx, 'Зберігайте найсмішніші сцени у вкладці «Інтерактив» → «📸 Момент»', innerMaxW), 68, y + 36);
    } else {
        topMoms.forEach(m => {
            if (y + 84 > stubY - 24) return;
            ctx.fillStyle = 'rgba(255,255,255,0.045)';
            ctx.fillRect(68, y, innerMaxW, 82);
            ctx.fillStyle = '#fda4af';
            ctx.font = '700 19px Consolas, monospace';
            const tLabel = String(m.timeLabel || '0:00');
            ctx.fillText(tLabel, 88, y + 30);
            const tLabelW = ctx.measureText(tLabel).width;
            ctx.fillStyle = '#9ca3af';
            ctx.font = '500 18px Inter, Arial, sans-serif';
            ctx.fillText(fitCanvasText(ctx, `— ${m.author || ''}`, innerMaxW - 60 - tLabelW), 104 + tLabelW, y + 30);
            ctx.fillStyle = '#ffffff';
            ctx.font = '600 21px Inter, Arial, sans-serif';
            ctx.fillText(fitCanvasText(ctx, `${m.emoji || '🎬'} ${m.caption || ''}`, innerMaxW - 44), 88, y + 63);
            y += 94;
        });
    }

    // Dashed perforation tear-off line
    ctx.strokeStyle = 'rgba(255,255,255,0.22)';
    ctx.lineWidth = 2.5;
    ctx.setLineDash([10, 10]);
    ctx.beginPath();
    ctx.moveTo(pad + notchR + 10, stubY);
    ctx.lineTo(W - pad - notchR - 10, stubY);
    ctx.stroke();
    ctx.setLineDash([]);

    // Bottom Tear-Off Stub with Stylized Barcode & Stats
    const totalReacts = (roomHeatPoints || []).length;
    ctx.fillStyle = '#e4e4e7';
    ctx.font = '700 20px Inter, Arial, sans-serif';
    ctx.fillText('КВИТОК НА ПАМ’ЯТЬ · TERASA WATCH TOGETHER', 68, stubY + 52);
    ctx.fillStyle = '#9ca3af';
    ctx.font = '500 17px Consolas, monospace';
    ctx.fillText(`РЕАКЦІЙ: ${totalReacts}  •  МОМЕНТІВ: ${roomMoments.length}  •  ДАТА: ${dateStr}`, 68, stubY + 84);

    // Stylized ticket barcode
    const bx = 68, by = stubY + 106, bw = W - 136, bh = 46;
    const seedStr = `${currentRoom?.code || 'TERASA'}${roomRatings.average}${roomMoments.length}`;
    let seed = 1337;
    for (let i = 0; i < seedStr.length; i++) seed = (seed * 31 + seedStr.charCodeAt(i)) % 99991;
    ctx.fillStyle = 'rgba(244,244,245,0.78)';
    for (let x = bx; x < bx + bw - 8;) {
        seed = (seed * 48271) % 2147483647;
        const barW = 2 + (seed % 5);
        const gapW = 2 + ((seed >> 3) % 4);
        ctx.fillRect(x, by, barW, bh);
        x += barW + gapW;
    }

    ctx.restore();

    // Subtle crisp border around scalloped ticket
    ctx.strokeStyle = 'rgba(255,255,255,0.16)';
    ctx.lineWidth = 2;
    ctx.stroke();
}

function downloadSummaryPng() {
    drawSummaryCanvas();
    const c = document.getElementById('summary-canvas');
    if (!c) return;
    try {
        const a = document.createElement('a');
        a.download = `terasa_watch_summary_${Date.now()}.png`;
        a.href = c.toDataURL('image/png');
        document.body.appendChild(a);
        a.click();
        a.remove();
        showToast('PNG-картку підсумку збережено!', 'success');
    } catch {
        showToast('Не вдалося експортувати PNG-картку', 'error');
    }
}

function copySummaryTelegram() {
    const lines = [
        '🎬 Підсумок вечора в Terasa Watch Together',
        `Фільм: ${currentRoom?.videoTitle || ''}`,
        roomRatings.count > 0
            ? `⭐ Оцінка компанії: ${roomRatings.average}/10 (${roomRatings.entries.map(e => `${e.username} ${e.score}`).join(', ')})`
            : '⭐ Оцінок ще немає',
        ...(roomMoments.length ? ['', '📸 Топ-моменти:', ...roomMoments.slice(0, 5).map(m => `• [${m.timeLabel}] ${m.emoji} ${m.caption} (${m.author})`)] : [])
    ];
    const text = lines.join('\n');

    if (navigator.clipboard?.writeText) {
        navigator.clipboard.writeText(text)
            .then(() => showToast('Підсумок скопійовано для Telegram!', 'success'))
            .catch(() => fallbackCopyText(text));
    } else {
        fallbackCopyText(text);
    }
}

function fallbackCopyText(text) {
    try {
        const ta = document.createElement('textarea');
        ta.value = text;
        ta.style.position = 'fixed';
        ta.style.opacity = '0';
        document.body.appendChild(ta);
        ta.select();
        const ok = document.execCommand('copy');
        ta.remove();
        showToast(ok ? 'Підсумок скопійовано для Telegram!' : 'Не вдалося скопіювати автоматично', ok ? 'success' : 'warning');
    } catch {
        showToast('Не вдалося скопіювати автоматично', 'warning');
    }
}

// ============================================================
// DOCUMENT PICTURE-IN-PICTURE API (Floating Video + Live Chat + Mic)
// ============================================================
let activePipWindow = null;
let pipVideoPlaceholder = null;
let restoringPip = false;

function updatePipButtonState(open) {
    const btn = document.getElementById('btn-doc-pip');
    if (!btn) return;
    btn.textContent = open ? '↩ Повернути вікно' : '🪟 Міні-вікно';
    btn.style.borderColor = open ? '#e11d48' : '';
}

window.syncPipMicButton = () => {
    if (!activePipWindow || activePipWindow.closed) return;
    const micBtn = activePipWindow.document.getElementById('pip-mic-btn');
    if (micBtn) {
        micBtn.textContent = inVoice ? (voiceMuted ? '🔇 Мікро' : '🎙 Мікро') : '🎙 Голос';
    }
};

window.closeDocumentPiP = () => {
    const win = activePipWindow;
    restoreVideoFromPip();
    if (win && !win.closed) {
        try { win.close(); } catch { }
    }
};

function restoreVideoFromPip() {
    if (restoringPip) return;
    restoringPip = true;
    try {
        const vbox = activePipWindow?.document?.getElementById('video-box') || document.getElementById('video-box');
        const stageCard = document.getElementById('stage-card');
        if (vbox && pipVideoPlaceholder && pipVideoPlaceholder.parentNode) {
            pipVideoPlaceholder.parentNode.replaceChild(vbox, pipVideoPlaceholder);
            pipVideoPlaceholder = null;
        } else if (vbox && stageCard && !stageCard.contains(vbox)) {
            const subBar = document.getElementById('sub-bar');
            if (subBar) stageCard.insertBefore(vbox, subBar);
            else stageCard.appendChild(vbox);
        }
        activePipWindow = null;
        updatePipButtonState(false);
    } finally {
        restoringPip = false;
    }
}

window.syncMessageToPip = (m) => {
    if (!activePipWindow || activePipWindow.closed) return;
    const feed = activePipWindow.document.getElementById('pip-chat-feed');
    if (!feed) return;
    const row = activePipWindow.document.createElement('div');
    row.className = 'pip-msg' + (m.isSystem ? ' sys' : '');
    row.innerHTML = m.isSystem
        ? `<span>${escapeHtml(m.text)}</span>`
        : `<strong>${escapeHtml(m.sender)}:</strong> <span>${escapeHtml(m.text)}</span>`;
    feed.appendChild(row);
    while (feed.children.length > 35) feed.firstChild.remove();
    feed.scrollTop = feed.scrollHeight;
};

window.toggleDocumentPiP = async () => {
    if (activePipWindow && !activePipWindow.closed) {
        window.closeDocumentPiP();
        return;
    }

    // Native Document Picture-in-Picture (Chrome / Edge / Firefox 151+)
    if ('documentPictureInPicture' in window) {
        const videoBox = document.getElementById('video-box');
        if (!videoBox || !videoBox.parentNode) return;

        try {
            const pipWin = await window.documentPictureInPicture.requestWindow({
                width: 460,
                height: 410
            });
            activePipWindow = pipWin;

            // Minimal crisp dark styles inside the floating mini-window
            const style = pipWin.document.createElement('style');
            style.textContent = `
                * { box-sizing: border-box; }
                html, body { margin:0; padding:0; height:100%; background:#0d0d12; color:#f4f4f5; font-family:Inter,system-ui,sans-serif; overflow:hidden; }
                .pip-shell { display:flex; flex-direction:column; height:100vh; }
                .pip-bar { display:flex; justify-content:space-between; align-items:center; gap:6px; padding:6px 10px; background:#15151f; border-bottom:1px solid #262636; font-size:12px; }
                .pip-btn { padding:4px 8px; border-radius:6px; border:1px solid #343445; background:#1f1f2b; color:#f4f4f5; font-size:11.5px; font-weight:600; cursor:pointer; }
                .pip-btn:hover { border-color:#e11d48; }
                #video-box { width:100%; aspect-ratio:16/9; background:#000; position:relative; flex-shrink:0; display:grid; place-items:center; overflow:hidden; }
                #video-box video, #video-box iframe, #yt-player-host { width:100%; height:100%; border:0; }
                .reactions-layer { position:absolute; right:10px; bottom:24px; top:10px; width:80px; pointer-events:none; overflow:hidden; }
                .float-react { position:absolute; bottom:0; font-size:22px; animation: floatUp 2.1s ease-out forwards; }
                @keyframes floatUp { 0%{transform:translateY(0);opacity:1} 100%{transform:translateY(-140px);opacity:0} }
                .pip-chat { flex:1; overflow-y:auto; padding:8px 10px; display:flex; flex-direction:column; gap:5px; font-size:12px; }
                .pip-msg { background:#1a1a25; padding:5px 8px; border-radius:7px; word-break:break-word; }
                .pip-msg.sys { background:transparent; color:#9ca3af; font-size:11px; text-align:center; padding:2px; }
                .pip-form { display:flex; gap:6px; padding:7px 9px; border-top:1px solid #262636; background:#13131b; }
                .pip-inp { flex:1; padding:6px 9px; border-radius:6px; border:1px solid #323244; background:#0d0d13; color:#fff; font-size:12.5px; outline:none; }
                .pip-inp:focus { border-color:#e11d48; }
                .pip-send { padding:6px 11px; border-radius:6px; border:none; background:#e11d48; color:#fff; font-weight:700; cursor:pointer; }
            `;
            pipWin.document.head.appendChild(style);
            pipWin.document.title = `Terasa · ${currentRoom?.name || 'Watch Together'}`;

            const shell = pipWin.document.createElement('div');
            shell.className = 'pip-shell';
            shell.innerHTML = `
                <div class="pip-bar">
                    <strong style="white-space:nowrap;overflow:hidden;text-overflow:ellipsis;">${escapeHtml(currentRoom?.videoTitle || 'Watch Together')}</strong>
                    <div style="display:flex;gap:5px;flex-shrink:0;">
                        <button type="button" id="pip-mic-btn" class="pip-btn">${inVoice ? (voiceMuted ? '🔇 Мікро' : '🎙 Мікро') : '🎙 Голос'}</button>
                        <button type="button" id="pip-back-btn" class="pip-btn">↩ Назад</button>
                    </div>
                </div>
                <div id="pip-video-slot"></div>
                <div id="pip-chat-feed" class="pip-chat"></div>
                <form id="pip-chat-form" class="pip-form">
                    <input type="text" id="pip-chat-inp" class="pip-inp" placeholder="Написати в чат..." maxlength="300" autocomplete="off">
                    <button type="submit" class="pip-send">→</button>
                </form>
            `;
            pipWin.document.body.appendChild(shell);

            // Leave a tidy placeholder in the main window & move live videoBox into PiP
            pipVideoPlaceholder = document.createElement('div');
            pipVideoPlaceholder.style.cssText = 'aspect-ratio:16/9;background:#101017;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:10px;color:#a1a1aa;font-size:13.5px;padding:16px;text-align:center;';
            pipVideoPlaceholder.innerHTML = '<div>🪟 Відео відкрито в міні-вікні поверх усіх програм</div><button type="button" class="d-btn-outline" onclick="closeDocumentPiP()">Повернути на сторінку</button>';
            videoBox.parentNode.replaceChild(pipVideoPlaceholder, videoBox);

            const slot = pipWin.document.getElementById('pip-video-slot');
            slot.replaceWith(videoBox);

            // Copy last 12 chat items cleanly into mini-chat
            const mainFeed = document.getElementById('chat-feed');
            const pipFeed = pipWin.document.getElementById('pip-chat-feed');
            if (mainFeed && pipFeed) {
                Array.from(mainFeed.children).slice(-12).forEach(el => {
                    const row = pipWin.document.createElement('div');
                    const isSys = el.classList.contains('sys');
                    row.className = 'pip-msg' + (isSys ? ' sys' : '');
                    if (isSys) {
                        row.textContent = el.textContent;
                    } else {
                        const author = el.querySelector('.chat-meta strong')?.textContent?.trim() || '';
                        const body = el.children[1]?.textContent?.trim() || el.textContent;
                        row.innerHTML = author
                            ? `<strong>${escapeHtml(author)}:</strong> <span>${escapeHtml(body)}</span>`
                            : `<span>${escapeHtml(body)}</span>`;
                    }
                    pipFeed.appendChild(row);
                });
                pipFeed.scrollTop = pipFeed.scrollHeight;
            }

            // Wire PiP controls
            pipWin.document.getElementById('pip-back-btn').onclick = () => window.closeDocumentPiP();
            const micBtn = pipWin.document.getElementById('pip-mic-btn');
            micBtn.onclick = async () => {
                if (!inVoice) await toggleVoiceChat(false);
                else await toggleVoiceMute();
                window.syncPipMicButton();
            };
            pipWin.document.getElementById('pip-chat-form').onsubmit = (e) => {
                e.preventDefault();
                const inp = pipWin.document.getElementById('pip-chat-inp');
                const txt = (inp.value || '').trim();
                if (!txt || !conn || !currentRoom) return;
                conn.invoke('SendChat', currentRoom.code, txt).catch(() => {});
                inp.value = '';
            };

            pipWin.addEventListener('pagehide', () => restoreVideoFromPip());
            updatePipButtonState(true);
            return;
        } catch (err) {
            restoreVideoFromPip();
            showToast('Не вдалося відкрити міні-вікно: ' + (err?.message || ''), 'warning');
        }
    }

    // Fallback: standard Video Picture-in-Picture for HTML5 <video>
    if (htmlVideo && document.pictureInPictureEnabled && typeof htmlVideo.requestPictureInPicture === 'function') {
        try {
            if (document.pictureInPictureElement) await document.exitPictureInPicture();
            else await htmlVideo.requestPictureInPicture();
            return;
        } catch { }
    }
    showToast('Міні-вікно поверх усіх програм підтримується в Chrome, Edge та Firefox 151+', 'info');
};


// ============================================================
// REVOLUTION 1: DYNAMIC AMBILIGHT (LIVE VIDEO EDGE BACKLIGHT)
// ============================================================
let ambilightEnabled = getTerasaSettings().ambilight !== false;
let ambilightTimer = null;
let ambilightCanvas = null;
let ambilightCtx = null;
let ambilightCrossOriginBlocked = false;

function updateAmbilightUI() {
    const stage = document.getElementById('stage-card');
    if (stage) stage.classList.toggle('ambilight-on', ambilightEnabled);
    const btn = document.getElementById('btn-ambilight');
    if (btn) btn.textContent = ambilightEnabled ? '🌈 Ambilight: ВКЛ' : '🌈 Ambilight: ВИМК';
}

window.toggleAmbilight = () => {
    ambilightEnabled = !ambilightEnabled;
    saveTerasaSettings({ ambilight: ambilightEnabled });
    updateAmbilightUI();
    if (ambilightEnabled) startAmbilightLoop();
    else stopAmbilightLoop();
    showToast(ambilightEnabled ? '🌈 Живий Ambilight увімкнено' : 'Ambilight вимкнено', 'info');
};

window.pulseAmbilightForEmoji = (emoji) => {
    if (!ambilightEnabled) return;
    const stage = document.getElementById('stage-card');
    if (!stage) return;
    const palette = {
        '🔥': ['rgba(239,68,68,0.52)', 'rgba(245,158,11,0.45)'],
        '😂': ['rgba(250,204,21,0.48)', 'rgba(251,146,60,0.42)'],
        '😮': ['rgba(56,189,248,0.48)', 'rgba(168,85,247,0.42)'],
        '❤️': ['rgba(225,29,72,0.52)', 'rgba(236,72,153,0.44)'],
        '👏': ['rgba(34,197,94,0.45)', 'rgba(250,204,21,0.38)'],
        '🍿': ['rgba(245,158,11,0.45)', 'rgba(225,29,72,0.40)']
    }[emoji];
    if (!palette) return;
    stage.style.setProperty('--amb-l', palette[0]);
    stage.style.setProperty('--amb-r', palette[1]);
};

function startAmbilightLoop() {
    updateAmbilightUI();
    if (ambilightTimer) clearInterval(ambilightTimer);
    if (!ambilightEnabled) return;
    ambilightCrossOriginBlocked = false;

    ambilightTimer = setInterval(() => {
        if (!ambilightEnabled || document.hidden || !currentRoom) return;
        const stage = document.getElementById('stage-card');
        if (!stage) return;

        // Live HTML5 <video> frame edge sampling
        if (htmlVideo && htmlVideo.readyState >= 2 && !htmlVideo.paused && !ambilightCrossOriginBlocked) {
            try {
                if (!ambilightCanvas) {
                    ambilightCanvas = document.createElement('canvas');
                    ambilightCanvas.width = 20;
                    ambilightCanvas.height = 12;
                    ambilightCtx = ambilightCanvas.getContext('2d', { willReadFrequently: true });
                }
                ambilightCtx.drawImage(htmlVideo, 0, 0, 20, 12);
                const d = ambilightCtx.getImageData(0, 0, 20, 12).data;
                const avgZone = (x0, x1, y0, y1) => {
                    let r = 0, g = 0, b = 0, cnt = 0;
                    for (let y = y0; y < y1; y++) {
                        for (let x = x0; x < x1; x++) {
                            const i = (y * 20 + x) * 4;
                            r += d[i]; g += d[i + 1]; b += d[i + 2]; cnt++;
                        }
                    }
                    if (!cnt) return 'rgba(225,29,72,0.3)';
                    return `rgba(${Math.round(r / cnt)}, ${Math.round(g / cnt)}, ${Math.round(b / cnt)}, 0.48)`;
                };
                stage.style.setProperty('--amb-l', avgZone(0, 4, 2, 10));
                stage.style.setProperty('--amb-r', avgZone(16, 20, 2, 10));
                stage.style.setProperty('--amb-t', avgZone(4, 16, 0, 3));
                return;
            } catch {
                ambilightCrossOriginBlocked = true; // Cross-origin stream -> adaptive cinema glow
            }
        }
    }, 180);
}

function stopAmbilightLoop() {
    if (ambilightTimer) { clearInterval(ambilightTimer); ambilightTimer = null; }
}

// ============================================================
// REVOLUTION 2: EMOTION HEATMAP TIMELINE
// ============================================================
let roomHeatPoints = [];

function getEstimatedVideoDurationSec() {
    if (htmlVideo && Number.isFinite(htmlVideo.duration) && htmlVideo.duration > 10) return htmlVideo.duration;
    if (ytPlayer && typeof ytPlayer.getDuration === 'function') {
        const yd = ytPlayer.getDuration();
        if (Number.isFinite(yd) && yd > 10) return yd;
    }
    const maxHeat = roomHeatPoints.reduce((m, p) => Math.max(m, Number(p.timeSeconds) || 0), 0);
    const cur = typeof getCurrentPlayerSec === 'function' ? getCurrentPlayerSec() : 0;
    return Math.max(60, maxHeat + 15, cur + 30);
}

function getEmotionPeakInfo() {
    if (!roomHeatPoints.length) return null;
    const dur = getEstimatedVideoDurationSec();
    const bins = 36;
    const step = dur / bins;
    const counts = Array.from({ length: bins }, () => ({ count: 0, emojis: {} }));
    roomHeatPoints.forEach(p => {
        const idx = Math.max(0, Math.min(bins - 1, Math.floor((Number(p.timeSeconds) || 0) / step)));
        counts[idx].count++;
        const em = p.emoji || '🔥';
        counts[idx].emojis[em] = (counts[idx].emojis[em] || 0) + 1;
    });
    let bestIdx = -1, bestCount = 0;
    counts.forEach((b, i) => { if (b.count > bestCount) { bestCount = b.count; bestIdx = i; } });
    if (bestIdx < 0 || bestCount === 0) return null;
    const topEmoji = Object.entries(counts[bestIdx].emojis).sort((a, b) => b[1] - a[1])[0]?.[0] || '🔥';
    return { timeSeconds: Math.floor(bestIdx * step), count: bestCount, emoji: topEmoji };
}

window.recordRoomHeat = (emoji) => {
    if (!currentRoom) return;
    const sec = typeof getCurrentPlayerSec === 'function' ? getCurrentPlayerSec() : 0;
    // Optimistically push locally & sync to server for all room members
    roomHeatPoints.push({ timeSeconds: sec, emoji: emoji || '🔥' });
    if (roomHeatPoints.length > 400) roomHeatPoints.shift();
    window.renderEmotionHeatmap();
    apiFetch(`/api/watchparty/rooms/${encodeURIComponent(currentRoom.code)}/heat`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ timeSeconds: sec, emoji: emoji || '🔥' })
    }).catch(() => {});
};

window.handleRemoteHeatUpdated = (heatDto) => {
    if (!heatDto || !Array.isArray(heatDto.points)) return;
    roomHeatPoints = heatDto.points;
    window.renderEmotionHeatmap();
};

window.renderEmotionHeatmap = () => {
    const bar = document.getElementById('emotion-heatmap-bar');
    if (!bar) return;
    if (!roomHeatPoints.length) {
        bar.style.display = 'none';
        return;
    }
    bar.style.display = 'flex';
    const dur = getEstimatedVideoDurationSec();
    const bins = 40;
    const step = dur / bins;
    const buckets = Array.from({ length: bins }, () => ({ count: 0, emojis: {} }));

    roomHeatPoints.forEach(p => {
        const idx = Math.max(0, Math.min(bins - 1, Math.floor((Number(p.timeSeconds) || 0) / step)));
        buckets[idx].count++;
        const em = p.emoji || '🔥';
        buckets[idx].emojis[em] = (buckets[idx].emojis[em] || 0) + 1;
    });

    const maxC = Math.max(1, ...buckets.map(b => b.count));
    const colorMap = { '🔥': '#f43f5e', '😂': '#fbbf24', '😮': '#38bdf8', '❤️': '#ec4899', '👏': '#22c55e', '🍿': '#fb923c' };

    const colsHtml = buckets.map((b, i) => {
        const sec = Math.floor(i * step);
        const hPct = b.count === 0 ? 10 : Math.max(24, Math.round((b.count / maxC) * 100));
        const topEm = Object.entries(b.emojis).sort((a, b2) => b2[1] - a[1])[0]?.[0] || '';
        const col = topEm ? (colorMap[topEm] || '#f43f5e') : 'rgba(255,255,255,0.08)';
        const tip = b.count > 0 ? `${topEm} ${formatTime(sec)} • ${b.count} реакц. (клік — перехід)` : formatTime(sec);
        return `<button type="button" class="hm-col" title="${escapeHtml(tip)}" onclick="jumpToTimecode(${sec})"><span style="height:${hPct}%;background:${col};opacity:${b.count > 0 ? 0.92 : 0.3};"></span></button>`;
    }).join('');

    const peak = getEmotionPeakInfo();
    const peakHtml = peak
        ? `<button type="button" class="tc-link" style="flex-shrink:0;" onclick="jumpToTimecode(${peak.timeSeconds})" title="Перейти на найемоційніший момент">🔥 Пік ${peak.emoji} ${formatTime(peak.timeSeconds)}</button>`
        : '';

    bar.innerHTML = `<span style="font-size:11px;color:#a1a1aa;white-space:nowrap;flex-shrink:0;">Емоції (${roomHeatPoints.length}):</span><div class="hm-track">${colsHtml}</div>${peakHtml}`;
    if (document.getElementById('summary-bg')?.classList.contains('open')) drawSummaryCanvas();
};

// ============================================================
// REVOLUTION 3: SYNCHRONIZED MOVIE BINGO 3x3
// ============================================================
let roomBingo = { active: false, theme: '', winnerName: '', winningLine: null, markedCount: 0, cells: [] };
let lastBingoWinnerShown = '';

window.openBingoModal = () => {
    if (!currentRoom) {
        showToast('Спочатку увійдіть у кімнату', 'warning');
        return;
    }
    document.getElementById('bingo-bg')?.classList.add('open');
    window.renderRoomBingo(roomBingo);
};
window.closeBingoModal = () => {
    document.getElementById('bingo-bg')?.classList.remove('open');
};

window.startRoomBingo = async (presetKey) => {
    if (!currentRoom) return;
    let payload = { theme: presetKey, actorName: AppState.username() };
    if (presetKey === 'custom') {
        const raw = (document.getElementById('bingo-custom-txt')?.value || '').trim();
        const lines = raw.split('\n').map(s => s.trim()).filter(Boolean);
        if (lines.length < 9) return showToast('Введіть щонайменше 9 рядків для картки 3×3', 'warning');
        payload = { theme: 'Своє Кіно-бінго', cells: lines.slice(0, 9), actorName: AppState.username() };
    }
    try {
        const res = await apiFetch(`/api/watchparty/rooms/${encodeURIComponent(currentRoom.code)}/bingo/start`, {
            method: 'POST', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload)
        });
        if (res.ok) {
            const dto = await res.json();
            lastBingoWinnerShown = '';
            window.renderRoomBingo(dto);
            showToast('🎯 Кіно-бінго запущено для всієї кімнати!', 'success');
        }
    } catch { showToast('Не вдалося запустити Кіно-бінго', 'error'); }
};

window.toggleBingoCell = async (idx) => {
    if (!currentRoom || !roomBingo.active) return;
    try {
        const res = await apiFetch(`/api/watchparty/rooms/${encodeURIComponent(currentRoom.code)}/bingo/toggle`, {
            method: 'POST', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ index: idx, actorName: AppState.username() })
        });
        if (res.ok) window.renderRoomBingo(await res.json());
    } catch { }
};

window.closeRoomBingo = async () => {
    if (!currentRoom) return;
    try {
        const res = await apiFetch(`/api/watchparty/rooms/${encodeURIComponent(currentRoom.code)}/bingo/close`, { method: 'POST' });
        if (res.ok) window.renderRoomBingo(await res.json());
    } catch { }
};

function spawnBingoCelebration() {
    if (typeof spawnFloatingReaction === 'function') {
        ['🎉', '🏆', '🔥', '✨', '🎊', '🍿'].forEach((em, i) => setTimeout(() => spawnFloatingReaction(em), i * 160));
    }
}

window.renderRoomBingo = (dto) => {
    roomBingo = dto || { active: false, theme: '', winnerName: '', winningLine: null, markedCount: 0, cells: [] };
    const badge = document.getElementById('bingo-btn-badge');
    if (badge) {
        badge.textContent = roomBingo.active ? (roomBingo.winnerName ? '🏆' : `(${roomBingo.markedCount}/9)`) : '';
    }
    const setupEl = document.getElementById('bingo-setup-pane');
    const boardEl = document.getElementById('bingo-board-pane');
    if (!setupEl || !boardEl) return;

    setupEl.style.display = roomBingo.active ? 'none' : 'block';
    boardEl.style.display = roomBingo.active ? 'block' : 'none';

    if (!roomBingo.active) return;

    const winSet = new Set(Array.isArray(roomBingo.winningLine) ? roomBingo.winningLine : []);
    if (roomBingo.winnerName && roomBingo.winnerName !== lastBingoWinnerShown) {
        lastBingoWinnerShown = roomBingo.winnerName;
        spawnBingoCelebration();
        showToast(`🏆 БІНГО! ${roomBingo.winnerName} закрив лінію!`, 'success');
    }

    const head = document.getElementById('bingo-board-head');
    if (head) {
        head.innerHTML = `
            <div>
                <strong style="color:#fff;font-size:14px;">${escapeHtml(roomBingo.theme || 'Кіно-бінго')}</strong>
                <span style="font-size:12px;color:#a1a1aa;margin-left:8px;">Відмічено: ${roomBingo.markedCount || 0} / 9</span>
            </div>
            ${roomBingo.winnerName ? `<span class="pill pill-green">🏆 БІНГО: ${escapeHtml(roomBingo.winnerName)}</span>` : ''}`;
    }

    const grid = document.getElementById('bingo-grid');
    if (grid) {
        grid.innerHTML = (roomBingo.cells || []).map(c => {
            const isWin = winSet.has(c.index);
            const cls = 'bingo-cell' + (c.marked ? ' marked' : '') + (isWin ? ' win' : '');
            const by = Array.isArray(c.markedBy) && c.markedBy.length ? c.markedBy[0] : '';
            return `
                <button type="button" class="${cls}" onclick="toggleBingoCell(${c.index})">
                    <span>${escapeHtml(c.text)}</span>
                    ${c.marked ? `<small>${isWin ? '🏆' : '✓'} ${escapeHtml(by)}</small>` : ''}
                </button>`;
        }).join('');
    }
};
