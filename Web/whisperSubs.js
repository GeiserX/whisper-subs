// WhisperSubs -- context menu integration
// Admins get "Generate Subtitles"; non-admins get "Request Subtitles" when the admin has enabled user
// requests (issue #112). On the item detail page both also get a "Translate into…" list: an admin queues
// the translation directly, a viewer submits it as a request. Loaded via script injection into
// Jellyfin's index.html. This script is served anonymously and is trusted for NOTHING — every check (who
// you are, what you can see, quota, which languages exist) is enforced server-side; the UI here only
// decides which controls to show. Every server string reaches the page through textContent.
(function () {
    'use strict';

    var cachedFor = null;     // user id that isAdmin and caps belong to
    var isAdmin = null;
    var caps = null;          // { enabled, autoApprove } from Requests/Capabilities (non-admins only)
    var translationTargets = null;   // [{ code, name }] from TranslationTargets, cached
    var pendingItemId = null;
    var menuObserver = null;
    var shownBtn = null;      // the button of the item page on screen
    var controlsFor = null;   // user id that the controls in the document were made for

    // Jellyfin's web client signs out and in without reloading the page, so what one user may do must not
    // answer for the next one. Returns the signed-in user's id, dropping the cache when it changed.
    function currentUser() {
        var id = ApiClient.getCurrentUserId();
        if (id !== cachedFor) {
            cachedFor = id;
            isAdmin = null;
            caps = null;
        }
        return id;
    }

    // Jellyfin keeps pages it left in the document, so the next user could go back to the last one's page and
    // read a reason that only an admin may see. Their controls and messages go as soon as the user changes.
    function dropControlsOfLastUser() {
        var id = window.ApiClient ? ApiClient.getCurrentUserId() : null;
        if (id === controlsFor) return;
        controlsFor = id;
        document.querySelectorAll('.btnWhisperSubsDetail, .btnWhisperSubsTranslate, .whisperSubsTranslateStatus, .whisperSubsJobStatus')
            .forEach(function (el) { el.remove(); });
    }

    // A failed lookup rejects, so resolveMode shows nothing and the next render asks again.
    function checkAdmin() {
        var id = currentUser();
        if (isAdmin !== null) return Promise.resolve(isAdmin);
        return ApiClient.getCurrentUser().then(function (user) {
            var admin = !!(user && user.Policy && user.Policy.IsAdministrator);
            if (id === cachedFor) isAdmin = admin;
            return admin;
        });
    }

    // A failed lookup answers "disabled" for now but is not cached, so the next page asks again.
    function getCapabilities() {
        var id = currentUser();
        if (caps !== null) return Promise.resolve(caps);
        try {
            var url = ApiClient.getUrl('Plugins/WhisperSubs/Requests/Capabilities');
            return ApiClient.ajax({ type: 'GET', url: url, dataType: 'json' }).then(function (resp) {
                var found = typeof resp === 'string' ? JSON.parse(resp) : resp;
                if (id === cachedFor) caps = found;
                return found;
            }).catch(function () { return { enabled: false }; });
        } catch (e) {
            return Promise.resolve({ enabled: false });
        }
    }

    // The languages a title can be translated into. The server's list is the only source, so the page
    // never offers a code the server refuses. Any error gives [] and the control is simply not added.
    function getTranslationTargets() {
        if (translationTargets !== null) return Promise.resolve(translationTargets);
        try {
            var url = ApiClient.getUrl('Plugins/WhisperSubs/TranslationTargets');
            return ApiClient.ajax({ type: 'GET', url: url, dataType: 'json' }).then(function (resp) {
                var list = typeof resp === 'string' ? JSON.parse(resp) : resp;
                translationTargets = Array.isArray(list) ? list : [];
                return translationTargets;
            }).catch(function () { return []; });
        } catch (e) {
            return Promise.resolve([]);
        }
    }

    // Decide what this user can do with the WhisperSubs entry:
    //   'admin' → Generate Subtitles (drives generation directly)
    //   'user'  → Request Subtitles (submits a request, subject to approval/quota)
    //   'none'  → nothing to show
    function resolveMode() {
        var id = currentUser();
        return checkAdmin().then(function (admin) {
            if (admin) return { mode: 'admin' };
            return getCapabilities().then(function (c) {
                return { mode: (c && c.enabled) ? 'user' : 'none' };
            });
        }).then(function (info) {
            // Somebody else signed in while the server was answering: this is not their answer.
            return id === currentUser() ? info : { mode: 'none' };
        }).catch(function () { return { mode: 'none' }; });
    }

    function showToast(message) {
        // Dashboard.alert with a string is the web client's toast, set through textContent.
        try { Dashboard.alert(message); }
        catch (e) { console.log('[WhisperSubs] ' + message); }
    }

    // A dialog that stays until it is closed, for a reason that takes longer to read than a toast lasts.
    function showProblem(message) {
        try { Dashboard.alert({ title: 'WhisperSubs', message: message }); }
        catch (e) { console.log('[WhisperSubs] ' + message); }
    }

    function closeDialog(el) {
        var dialog = el.closest('dialog');
        if (dialog && dialog.close) {
            dialog.close();
            return;
        }
        var btn = el.closest('.actionSheet');
        if (btn) {
            var cancel = btn.querySelector('.btnCloseActionSheet');
            if (cancel) cancel.click();
        }
    }

    function generateSubtitles(itemId) {
        var url = ApiClient.getUrl('Plugins/WhisperSubs/Items/' + itemId + '/GenerateAll', { language: 'auto' });
        return ApiClient.ajax({ type: 'POST', url: url, dataType: 'json' });
    }

    function requestSubtitles(itemId) {
        var url = ApiClient.getUrl('Plugins/WhisperSubs/Items/' + itemId + '/Request', { language: 'auto' });
        return ApiClient.ajax({ type: 'POST', url: url, dataType: 'json' });
    }

    function translateItem(itemId, target) {
        var url = ApiClient.getUrl('Plugins/WhisperSubs/Items/' + itemId + '/Translate', { target: target });
        return ApiClient.ajax({ type: 'POST', url: url, dataType: 'json' });
    }

    function requestTranslation(itemId, target) {
        var url = ApiClient.getUrl('Plugins/WhisperSubs/Items/' + itemId + '/Request', { language: 'auto', target: target });
        return ApiClient.ajax({ type: 'POST', url: url, dataType: 'json' });
    }

    // A viewer's translation errors map to fixed text by status only: no server text reaches a viewer.
    function userTranslateErrorText(xhr) {
        var status = xhr && xhr.status;
        if (status === 409) return 'WhisperSubs: That language cannot be made on this server right now';
        if (status === 400) return 'WhisperSubs: This title cannot be translated';
        return userRequestErrorText(xhr);
    }

    // An admin sees the server's reason when the rejection carries a JSON body; otherwise the status.
    function adminErrorText(xhr, what) {
        var fallback = 'WhisperSubs: Could not queue the ' + what + ' (HTTP ' + ((xhr && xhr.status) || '?') + ')';
        if (!xhr || typeof xhr.json !== 'function') return Promise.resolve(fallback);
        return xhr.json().then(function (body) {
            return body && typeof body.error === 'string' && body.error ? 'WhisperSubs: ' + body.error : fallback;
        }).catch(function () { return fallback; });
    }

    function runTranslate(mode, itemId, target, name, setStatus) {
        if (mode === 'admin') {
            setStatus('WhisperSubs: Queuing translation...');
            return translateItem(itemId, target).then(function (response) {
                var data = typeof response === 'string' ? JSON.parse(response) : response;
                var count = data && data.queued != null ? data.queued : 0;
                setStatus('WhisperSubs: ' + (count === 0 ? 'Already in the queue for ' + name
                    : 'Queued ' + count + ' title(s) for ' + name) +
                    '. Titles that already have it, or whose audio is already ' + name + ', are skipped.', target);
                showNewJob(itemId);
            }).catch(function (xhr) {
                return adminErrorText(xhr, 'translation').then(setStatus);
            });
        }
        setStatus('WhisperSubs: Requesting translation...');
        return requestTranslation(itemId, target).then(function (response) {
            var data = typeof response === 'string' ? JSON.parse(response) : response;
            setStatus(userRequestResultText(data), target);
            showNewJob(itemId);
        }).catch(function (xhr) {
            setStatus(userTranslateErrorText(xhr));
        });
    }

    // What the server accepts for this item, as in MediaItemResolver: 'video' and 'show' can be transcribed
    // and translated, 'audio' and 'album' only transcribed (lyrics). 'show' and 'album' hold many titles. People, collections, playlists, live TV and folders
    // are neither, and get no controls. A failed lookup answers null too, and the next render asks again.
    var ITEM_KINDS = {
        Movie: 'video', Episode: 'video', Video: 'video', MusicVideo: 'video', Trailer: 'video',
        Series: 'show', Season: 'show',
        Audio: 'audio', AudioBook: 'audio', MusicAlbum: 'album'
    };
    function getItemKind(itemId) {
        try {
            return ApiClient.getItem(ApiClient.getCurrentUserId(), itemId).then(function (item) {
                return (item && ITEM_KINDS[item.Type]) || null;
            }).catch(function () { return null; });
        } catch (e) {
            return Promise.resolve(null);
        }
    }

    // "Translate into…" next to the Subtitles button. Native <select>; option labels and every status
    // message go through textContent.
    function injectTranslateControl(page, anchor, mode, itemId) {
        getTranslationTargets().then(function (targets) {
            if (!targets || targets.length === 0 || !anchor.isConnected) return; // not connected: the user changed
            if (page.querySelector('.btnWhisperSubsTranslate')) return; // guard against a double inject

            var select = document.createElement('select');
            select.className = 'btnWhisperSubsTranslate detailButton';
            select.setAttribute('aria-label', 'Translate into');

            var placeholder = document.createElement('option');
            placeholder.value = '';
            placeholder.textContent = 'Translate into\u2026';
            select.appendChild(placeholder);

            var names = {};
            for (var i = 0; i < targets.length; i++) {
                var t = targets[i];
                if (!t || typeof t.code !== 'string') continue;
                var opt = document.createElement('option');
                opt.value = t.code;
                opt.textContent = typeof t.name === 'string' ? t.name : t.code;
                names[t.code] = opt.textContent;
                select.appendChild(opt);
            }

            var status = document.createElement('div');
            status.className = 'whisperSubsTranslateStatus';
            status.setAttribute('role', 'status');
            status.style.overflowWrap = 'anywhere'; // a server's reason can hold a long address
            // acceptedFor: the target the server has just accepted, whose job line will replace this message.
            function setStatus(text, acceptedFor) {
                status.textContent = text;
                status.acceptedFor = acceptedFor;
                status.style.marginBottom = text ? '1em' : '';
            }

            select.addEventListener('change', function () {
                var code = select.value;
                if (!code) return;
                select.disabled = true;
                runTranslate(mode, itemId, code, names[code] || code, setStatus).then(function () {
                    select.value = '';
                    setTimeout(function () { select.disabled = false; }, 3000); // debounce repeat picks
                });
            });

            // The message goes under the title bar, not in the button row: a long text there takes all the
            // width and squeezes the item's title to nothing (issue #259). In a narrow window the list alone
            // does the same, so it goes there too.
            var content = page.querySelector('.detailPagePrimaryContent');
            if (content) {
                content.insertAdjacentElement('afterbegin', status);
            }
            function placeList() {
                var home = content && window.innerWidth < 1000 ? content : anchor.parentNode;
                if (select.parentNode === home) return;
                select.style.display = home === content ? 'block' : '';
                select.style.margin = home === content ? '0 0 1em' : '';
                if (home === content) content.insertAdjacentElement('afterbegin', select);
                else anchor.insertAdjacentElement('afterend', select);
            }
            placeList();
            window.addEventListener('resize', function onResize() {
                if (select.isConnected) placeList();
                else window.removeEventListener('resize', onResize); // Jellyfin has dropped this page
            });
            if (!content) {
                select.insertAdjacentElement('afterend', status);
            }
        });
    }

    // What the server knows about this title: its jobs for an admin, their own requests for a viewer.
    function getItemStatus(mode, itemId) {
        try {
            var url = ApiClient.getUrl('Plugins/WhisperSubs/Items/' + itemId + (mode === 'admin' ? '/Jobs' : '/RequestStatus'));
            return ApiClient.ajax({ type: 'GET', url: url, dataType: 'json' }).then(function (resp) {
                return typeof resp === 'string' ? JSON.parse(resp) : resp;
            }).catch(function () { return null; });
        } catch (e) {
            return Promise.resolve(null);
        }
    }

    // "16:47", or "Mon 16:47" when that was not today.
    function clock(when) {
        var d = new Date(when), form = { hour: '2-digit', minute: '2-digit' };
        if (isNaN(d.getTime())) return 'an unknown time';
        if (d.toDateString() !== new Date().toDateString()) form.weekday = 'short';
        return d.toLocaleString([], form);
    }

    // One row of the admin's job status in words: { text, busy, percent }. A title is one job, so it gets a
    // sentence; a season, show or album gets counts.
    function jobText(job, single) {
        var busy = job.waiting + job.running > 0;
        var percent = job.running === 1 && job.progress > 0 ? job.progress : 0;
        var why = job.reason ? ' ' + job.reason : '';
        if (!single) {
            var parts = [[job.running, 'being made now'], [job.waiting, 'waiting'], [job.made, 'made'],
                [job.nothingNew, 'needed nothing new'], [job.failed, 'failed']]
                .filter(function (p) { return p[0] > 0; })
                .map(function (p) { return p[0] + ' ' + p[1]; });
            return { text: parts.join(', ') + '.' + why, busy: busy, percent: 0 };
        }
        if (job.running) return { text: 'Being made now.', busy: true, percent: percent };
        if (job.waiting) {
            return { text: (job.retrying ? 'The last try failed. Waiting to try again.' : 'Waiting in the queue.') + why, busy: true };
        }
        var at = clock(job.endedAt);
        if (job.failed) return { text: 'Failed at ' + at + '.' + why, busy: false };
        if (job.made) return { text: 'Made at ' + at + '.', busy: false, reload: ' Reload this page to choose it in the list.' };
        return { text: 'Checked at ' + at + ', and nothing new was needed.', busy: false };
    }

    // The same for a viewer's own request. Branches on the server's state names only.
    function requestText(request) {
        var at = clock(request.updatedAt);
        if (request.state === 'Pending') return { text: 'Waiting for an admin to approve your request.', busy: true };
        if (request.state === 'Queued') return { text: request.running ? 'Being made now.' : 'Approved, and waiting in the queue.', busy: true };
        // Finished also when the subtitle was there already, so this does not promise a new one.
        if (request.state === 'Completed') {
            return { text: 'Your request was finished at ' + at + '.', busy: false, reload: ' If the subtitle is not in the list, reload this page.' };
        }
        if (request.state === 'Declined') return { text: 'An admin declined your request at ' + at + '.', busy: false };
        return { text: 'Your request failed at ' + at + '. Ask the admin of this server.', busy: false };
    }

    // The lines under the title that say what happens to this title's subtitles. Everything goes through
    // textContent. The percentage is hidden from screen readers, which would read out every step.
    function createJobLines(page, row) {
        var box = page.querySelector('.whisperSubsJobStatus');
        if (!box) {
            box = document.createElement('div');
            box.className = 'whisperSubsJobStatus';
            box.setAttribute('role', 'status');
            box.style.overflowWrap = 'anywhere'; // a reason can hold a long address
            var content = page.querySelector('.detailPagePrimaryContent');
            if (content) content.insertAdjacentElement('afterbegin', box);
            else row.insertAdjacentElement('afterend', box);
        }
        var shown = null;
        function show(lines) {
            var text = lines.map(function (l) { return l.text; }).join('\n');
            if (text !== shown) {
                shown = text;
                box.textContent = '';
                lines.forEach(function (l) {
                    var div = document.createElement('div');
                    var words = document.createElement('span');
                    words.textContent = l.text;
                    var percent = document.createElement('span');
                    percent.setAttribute('aria-hidden', 'true');
                    div.appendChild(words);
                    div.appendChild(percent);
                    box.appendChild(div);
                });
                box.style.marginBottom = lines.length ? '1em' : '';
            }
            lines.forEach(function (l, i) { box.children[i].children[1].textContent = l.percent ? ' ' + l.percent + '%' : ''; });
        }
        show([]);
        return show;
    }

    // Shows the state of this title's jobs, and asks again while something is still to happen. onStatus gets
    // every answer and the rows in it. Returns the function that asks now.
    function followTitle(mode, itemId, kind, btn, show, onStatus) {
        var user = ApiClient.getCurrentUserId();
        var timer = null, asked = 0, busy = false, seenBusy = {};

        function later(ms) {
            clearTimeout(timer);
            timer = setTimeout(function () {
                // Jellyfin keeps a page it left in the document, hidden.
                if (btn.isConnected && btn.offsetParent === null) return later(ms);
                refresh();
            }, ms);
        }

        // expectWork: something was just queued, so keep asking even when this lookup fails.
        function refresh(expectWork) {
            busy = busy || !!expectWork;
            if (!btn.isConnected || ApiClient.getCurrentUserId() !== user) return;
            var mine = ++asked;
            Promise.all([getItemStatus(mode, itemId), getTranslationTargets()]).then(function (found) {
                if (mine !== asked || ApiClient.getCurrentUserId() !== user) return; // a newer answer is on its way
                var status = found[0], names = {};
                if (!status) { // the lookup failed, which says nothing
                    if (busy) later(15000);
                    return;
                }
                found[1].forEach(function (t) { names[t.code] = t.name; });
                var rows = (mode === 'admin' ? status.jobs : status.requests) || [];
                var single = kind === 'video' || kind === 'audio';
                function named(target, text) {
                    return (target ? names[target] || target : kind === 'audio' || kind === 'album' ? 'Lyrics' : 'Subtitles') + ': ' + text;
                }
                var lines = rows.map(function (row) {
                    var line = mode === 'admin' ? jobText(row, single) : requestText(row);
                    var key = row.target || '';
                    if (line.busy) seenBusy[key] = true;
                    else if (line.reload && single && seenBusy[key]) line.text += line.reload;
                    line.text = named(row.target, line.text);
                    return line;
                });
                // An episode of an approved season leaves the request when it is done, however it ended.
                Object.keys(seenBusy).forEach(function (key) {
                    if (rows.some(function (r) { return (r.target || '') === key; })) return;
                    lines.push({ text: named(key, 'No longer waiting. Reload this page to see whether the subtitle was made.'), busy: false });
                });
                show(lines);
                onStatus(status, rows);
                busy = !!status.state || lines.some(function (l) { return l.busy; });
                if (busy) later(expectWork ? 2000 : mode === 'admin' && single ? 5000 : 15000); // a job often starts at once
            });
        }
        return refresh;
    }

    // Brings the item's page up to date after something was queued, also when Jellyfin has it hidden.
    function showNewJob(itemId) {
        document.querySelectorAll('.btnWhisperSubsDetail').forEach(function (btn) {
            if (btn.whisperSubs && btn.whisperSubs.itemId === itemId) btn.whisperSubs.refresh(true);
        });
    }

    // Client-side result text for a user request. Branches on the server's state ENUM name only (a
    // constant), never echoing server free-text — keeps this XSS-safe even though titles/usernames can
    // contain markup.
    function userRequestResultText(data) {
        var state = data && data.state;
        // A show or season says how many titles it covers, so nobody asks for each episode as well.
        var count = data && Number(data.itemCount);
        var what = 'WhisperSubs: Requested' + (count > 1 ? ' ' + count + ' titles' : '');
        if (state === 'Queued') return what + ' — added to the queue';
        if (state === 'Pending') return what + ' — pending admin approval';
        return 'WhisperSubs: Subtitle request submitted';
    }

    function userRequestErrorText(xhr) {
        var status = xhr && xhr.status;
        if (status === 429) return 'WhisperSubs: You have reached your request limit — try again later';
        if (status === 503) return 'WhisperSubs: The request queue is full — try again later';
        if (status === 409) return 'WhisperSubs: Subtitles cannot be made on this server right now';
        return 'WhisperSubs: Could not submit request';
    }

    // Says that the server is still working on it, but only when the answer is slow: shown at once, it was
    // still on screen next to the answer. Settles with the answer.
    function announceIfSlow(message, answer) {
        var timer = setTimeout(function () { showToast(message); }, 1000);
        return answer.then(function (response) {
            clearTimeout(timer);
            return response;
        }, function (xhr) {
            clearTimeout(timer);
            throw xhr;
        });
    }

    function runAction(mode, itemId) {
        if (mode === 'admin') {
            return announceIfSlow('WhisperSubs: Queuing...', generateSubtitles(itemId)).then(function (response) {
                showNewJob(itemId);
                var data = typeof response === 'string' ? JSON.parse(response) : response;
                var count = data && data.queued != null ? data.queued : (data && data.count) || 1;
                showToast(count === 0 ? 'WhisperSubs: Already in the queue'
                    : 'WhisperSubs: Queued ' + count + ' item(s) for subtitle generation. Subtitles already made are kept.');
            }).catch(function (xhr) {
                return adminErrorText(xhr, 'subtitles').then(showProblem);
            });
        }
        return announceIfSlow('WhisperSubs: Requesting...', requestSubtitles(itemId)).then(function (response) {
            var data = typeof response === 'string' ? JSON.parse(response) : response;
            showToast(userRequestResultText(data));
            showNewJob(itemId);
            return data && data.state;
        }).catch(function (xhr) {
            showToast(userRequestErrorText(xhr));
        });
    }

    function createMenuItem(itemId, mode) {
        var label = mode === 'admin' ? 'Generate Subtitles' : 'Request Subtitles';

        // Match Jellyfin's exact action sheet button structure.
        var btn = document.createElement('button');
        btn.setAttribute('is', 'emby-button');
        btn.type = 'button';
        btn.className = 'listItem listItem-button actionSheetMenuItem btnWhisperSubs';
        btn.setAttribute('data-id', 'whispersubs');

        btn.innerHTML =
            '<span class="actionsheetMenuItemIcon listItemIcon listItemIcon-transparent material-icons subtitles" aria-hidden="true"></span>' +
            '<div class="listItemBody actionsheetListItemBody">' +
                '<div class="listItemBodyText actionSheetItemText"></div>' +
            '</div>';
        // Label via textContent (never innerHTML) so the injected payload stays static/safe.
        btn.querySelector('.actionSheetItemText').textContent = label;

        btn.addEventListener('click', function () {
            closeDialog(btn);
            runAction(mode, itemId);
        });

        return btn;
    }

    function injectIntoActionSheet(sheet) {
        if (!pendingItemId) return;
        if (sheet.querySelector('.btnWhisperSubs')) return;

        resolveMode().then(function (info) {
            if (info.mode === 'none') return;
            if (sheet.querySelector('.btnWhisperSubs')) return; // re-check after async to avoid a double-inject

            var scroller = sheet.querySelector('.actionSheetScroller') || sheet;
            var cancelDiv = scroller.querySelector('.buttons');
            var menuItem = createMenuItem(pendingItemId, info.mode);

            if (cancelDiv) {
                scroller.insertBefore(menuItem, cancelDiv);
            } else {
                scroller.appendChild(menuItem);
            }
        });
    }

    function watchForActionSheet() {
        // Disconnect any previous observer
        if (menuObserver) menuObserver.disconnect();

        menuObserver = new MutationObserver(function (mutations) {
            for (var i = 0; i < mutations.length; i++) {
                var added = mutations[i].addedNodes;
                for (var j = 0; j < added.length; j++) {
                    var node = added[j];
                    if (node.nodeType !== 1) continue;

                    var sheet = null;
                    if (node.classList && node.classList.contains('actionSheet')) {
                        sheet = node;
                    } else if (node.querySelector) {
                        sheet = node.querySelector('.actionSheet');
                    }

                    if (sheet) {
                        menuObserver.disconnect();
                        menuObserver = null;
                        injectIntoActionSheet(sheet);
                        return;
                    }
                }
            }
        });

        menuObserver.observe(document.body, { childList: true, subtree: true });

        // Auto-disconnect after 3 seconds
        setTimeout(function () {
            if (menuObserver) {
                menuObserver.disconnect();
                menuObserver = null;
            }
        }, 3000);
    }

    // Capture clicks on three-dot menu triggers everywhere
    document.addEventListener('click', function (e) {
        try {
            if (!e.target || e.target.nodeType !== 1) return;
            var trigger = e.target.closest('.btnMoreCommands, [data-action="menu"]');
            if (!trigger) return;

            // Try to get item ID from the nearest card/item element
            var card = trigger.closest('[data-id]');
            if (card) {
                pendingItemId = card.getAttribute('data-id');
            } else {
                // Detail page fallback: extract from URL hash
                var hash = window.location.hash || '';
                var q = hash.indexOf('?');
                if (q !== -1) {
                    var params = new URLSearchParams(hash.substring(q + 1));
                    pendingItemId = params.get('id');
                }
            }

            if (pendingItemId) {
                watchForActionSheet();
            }
        } catch (err) {
            return;
        }
    }, true); // capture phase to run before Jellyfin's handler

    // Inject a visible "Generate/Request Subtitles" button onto the item detail page (issue #94/#112),
    // in addition to the three-dot context-menu item above. Fail-silent: never throw into the host page.
    function injectDetailButton() {
        try {
            var page = document.querySelector('.libraryPage:not(.hide), .itemDetailPage:not(.hide), .detailPage:not(.hide)');
            if (!page) return;

            // Read the item id from the URL hash at this moment into a LOCAL var
            // (deliberately NOT the module-global pendingItemId, which tracks the ⋮ menu target).
            var hash = window.location.hash || '';
            var m = hash.match(/[?&]id=([^&]+)/);
            if (!m) return;
            var itemId = decodeURIComponent(m[1]);

            // Different Jellyfin versions use different button-row classes.
            var row = page.querySelector('.mainDetailButtons, .detailButtons, .itemActionsBottom, .detailButtonsContainer');
            if (!row) return;

            var there = row.querySelector('.btnWhisperSubsDetail');
            if (there) {
                // Back on a page Jellyfin kept: what it says may be old.
                if (there !== shownBtn && there.whisperSubs && there.whisperSubs.itemId === itemId) {
                    shownBtn = there;
                    there.whisperSubs.refresh();
                }
                return;
            }

            var user = ApiClient.getCurrentUserId();
            Promise.all([getItemKind(itemId), resolveMode()]).then(function (found) {
                var kind = found[0], info = found[1];
                if (ApiClient.getCurrentUserId() !== user) return;
                if (!kind || info.mode === 'none') return;
                if (row.querySelector('.btnWhisperSubsDetail')) return; // re-check after async

                var label = info.mode === 'admin' ? 'Subtitles' : 'Request Subs';

                var btn = document.createElement('button');
                btn.setAttribute('is', 'emby-button');
                btn.type = 'button';
                btn.className = 'button-flat detailButton emby-button btnWhisperSubsDetail';
                btn.title = info.mode === 'admin' ? 'Generate subtitles' : 'Request subtitles';
                btn.innerHTML =
                    '<div class="detailButton-content">' +
                        '<span class="material-icons detailButton-icon subtitles" aria-hidden="true"></span>' +
                        '<span class="detailButton-icon-text"></span>' +
                    '</div>';
                // Label via textContent (never innerHTML) so the injected payload stays static/safe.
                btn.querySelector('.detailButton-icon-text').textContent = label;

                // A viewer's button shows the state of their request, from the moment they make it. It is
                // asked again while the page is open, so a declined or finished request frees the button.
                var sending = false; // an answer that arrives during a press must not free the button
                function showRequestState(state) {
                    btn.querySelector('.detailButton-icon-text').textContent =
                        !state ? label : (state === 'Pending') ? 'Awaiting approval' : 'Queued';
                    btn.title = !state ? 'Request subtitles'
                        : (state === 'Pending') ? 'Subtitle request pending approval' : 'Subtitle request queued';
                    btn.disabled = sending || !!state;
                }

                btn.addEventListener('click', function (e) {
                    e.preventDefault();
                    if (btn.disabled) return;
                    btn.disabled = sending = true;
                    runAction(info.mode, itemId).then(function (state) {
                        sending = false;
                        if (info.mode === 'user' && state) {
                            showRequestState(state);
                            return;
                        }
                        setTimeout(function () { btn.disabled = false; }, 3000); // debounce double-clicks
                    });
                });

                row.appendChild(btn);
                if (kind === 'video' || kind === 'show') injectTranslateControl(page, btn, info.mode, itemId);

                var refresh = followTitle(info.mode, itemId, kind, btn, createJobLines(page, row), function (status, rows) {
                    if (info.mode === 'user') showRequestState(status.state);
                    var message = page.querySelector('.whisperSubsTranslateStatus');
                    if (message && message.acceptedFor && rows.some(function (r) { return r.target === message.acceptedFor; })) {
                        message.textContent = message.style.marginBottom = '';
                        message.acceptedFor = null;
                    }
                });
                btn.whisperSubs = { itemId: itemId, refresh: refresh };
                shownBtn = btn;
                refresh();
            });
        } catch (err) {
            console.debug('[WhisperSubs] injectDetailButton error', err);
            return;
        }
    }

    // Jellyfin rebuilds the detail DOM on each SPA navigation, so re-run on nav + render.
    var detailInjectTimer = null;
    function scheduleDetailInject() {
        dropControlsOfLastUser();
        // Cheap early-exit: this fires on every DOM mutation via the body observer, so on non-detail
        // pages (library grids, home, search) do almost nothing. A detail page always carries an item
        // id in the hash; if there's none, skip without touching the timer.
        if ((window.location.hash || '').indexOf('id=') === -1) { shownBtn = null; return; }
        if (detailInjectTimer) clearTimeout(detailInjectTimer);
        detailInjectTimer = setTimeout(injectDetailButton, 150);
    }
    window.addEventListener('hashchange', scheduleDetailInject);
    window.addEventListener('popstate', scheduleDetailInject);
    // Back in this tab: another tab, or an admin, may have changed what the page says.
    document.addEventListener('visibilitychange', function () {
        if (!document.hidden && shownBtn && shownBtn.whisperSubs) shownBtn.whisperSubs.refresh();
    });
    var detailObserver = new MutationObserver(scheduleDetailInject);

    // Our tag sits in <head> without defer, so this file runs before <body> exists and before anyone is
    // signed in. Observing a null body throws and ends the script here, so wait for both (issue #259).
    function start() {
        if (!document.body || !window.ApiClient || !ApiClient.getCurrentUserId()) {
            setTimeout(start, 500);
            return;
        }

        detailObserver.observe(document.body, { childList: true, subtree: true });
        scheduleDetailInject(); // initial attempt

        // Visible (console.log, not console.debug which browsers hide by default) so an admin can confirm
        // in DevTools that the injected script actually loaded — and see which mode applies. (Issue #94/#112.)
        console.log('[WhisperSubs] client script loaded');
        resolveMode().then(function (info) {
            if (info.mode === 'admin') {
                console.log('[WhisperSubs] administrator — "Generate Subtitles" button + menu and "Translate into" list enabled');
            } else if (info.mode === 'user') {
                console.log('[WhisperSubs] user requests enabled — "Request Subtitles" button + menu and "Translate into" list enabled');
            } else {
                console.log('[WhisperSubs] no WhisperSubs entry: you are not an administrator and user requests are disabled by the admin');
            }
        });
    }
    start();
})();
