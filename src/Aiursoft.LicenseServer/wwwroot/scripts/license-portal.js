(() => {
    const VALID_TABS = new Set(['licenses', 'devices', 'orders']);
    const RECENT_GUEST_ORDERS_KEY = 'anduinos_recent_guest_orders';
    const RECENT_GUEST_ORDERS_TTL_MS = 7 * 24 * 60 * 60 * 1000;
    const MAX_RECENT_GUEST_ORDERS = 5;
    const RECENT_DELIVERY_STORAGE_KEY = 'anduinos_paddle_recent_delivery';
    const PENDING_TX_STORAGE_KEY = 'anduinos_paddle_pending_tx';
    const RECENT_DELIVERY_TTL_MS = 15 * 60 * 1000;

    let activeClaim = null;
    let resendTimer = null;
    let resendSecondsLeft = 0;

    function formatTemplate(template, vars) {
        return String(template || '').replace(/__([A-Z]+)__/g, (_, key) => {
            return Object.prototype.hasOwnProperty.call(vars, key) ? vars[key] : '';
        });
    }

    function getAntiForgeryToken() {
        const input = document.querySelector('input[name="__RequestVerificationToken"]');
        return input ? input.value : '';
    }

    function getGuestClaimConfig() {
        const host = document.getElementById('guestClaimConfig');
        if (!host) {
            return null;
        }
        const d = host.dataset;
        return {
            inspectUrl: d.inspectUrl || '/MyLicenses/InspectLocalHints',
            sendOtpUrl: d.sendOtpUrl || '/MyLicenses/SendClaimOtp',
            verifyOtpUrl: d.verifyOtpUrl || '/MyLicenses/VerifyClaimOtp',
            dismissUrl: d.dismissUrl || '/MyLicenses/DismissOrderClaim',
            uiLocale: (d.uiLocale || document.documentElement.lang || '').trim(),
            autoOpenClaim: d.autoOpenClaim === 'true',
            hasLicenses: d.hasLicenses === 'true',
            i18n: {
                verifyLink: d.i18nVerifyLink || 'Verify & Link Order',
                notMine: d.i18nNotMine || 'Not mine — clear from this browser',
                sendCode: d.i18nSendCode || 'Send 6-Digit Code',
                resendCode: d.i18nResendCode || 'Resend Code',
                resendWait: d.i18nResendWait || 'Resend in __SECONDS__s',
                sandbox: d.i18nSandbox || 'Sandbox',
                devicesActive: d.i18nDevicesActive || '__COUNT__ active device(s)',
                orderMeta: d.i18nOrderMeta || '__DATE__ · __EMAIL__',
                orderMetaNoEmail: d.i18nOrderMetaNoEmail || '__DATE__ · No email on record',
                step1EmailMatch: d.i18nStep1EmailMatch || 'To keep your license safe, we will send a 6-digit verification code to __EMAIL__ before linking this order.',
                step1LocalHint: d.i18nStep1LocalHint || 'This browser remembers a recent guest order (__EMAIL__). Verify ownership with a 6-digit code sent to that checkout email — or enter your 20-character activation code.',
                step1NoEmail: d.i18nStep1NoEmail || 'No email address is recorded on this order. Enter your 20-character activation code or contact billing support to link it.',
                genericError: d.i18nGenericError || 'Something went wrong. Please try again.'
            }
        };
    }

    function loadRecentGuestHints() {
        try {
            const raw = window.localStorage.getItem(RECENT_GUEST_ORDERS_KEY);
            if (!raw) {
                return [];
            }
            const parsed = JSON.parse(raw);
            if (!Array.isArray(parsed)) {
                window.localStorage.removeItem(RECENT_GUEST_ORDERS_KEY);
                return [];
            }
            const now = Date.now();
            const valid = parsed.filter(item =>
                item &&
                typeof item.transactionId === 'string' &&
                typeof item.claimToken === 'string' &&
                typeof item.savedAt === 'number' &&
                now - item.savedAt <= RECENT_GUEST_ORDERS_TTL_MS).slice(0, MAX_RECENT_GUEST_ORDERS);
            if (valid.length !== parsed.length) {
                if (valid.length === 0) {
                    window.localStorage.removeItem(RECENT_GUEST_ORDERS_KEY);
                } else {
                    window.localStorage.setItem(RECENT_GUEST_ORDERS_KEY, JSON.stringify(valid));
                }
            }
            return valid;
        } catch {
            return [];
        }
    }

    function removeLocalGuestHints(transactionIds) {
        if (!Array.isArray(transactionIds) || transactionIds.length === 0) {
            return;
        }
        const dropSet = new Set(transactionIds.filter(Boolean));
        if (dropSet.size === 0) {
            return;
        }
        try {
            const current = loadRecentGuestHints();
            const next = current.filter(item => !dropSet.has(item.transactionId));
            if (next.length === 0) {
                window.localStorage.removeItem(RECENT_GUEST_ORDERS_KEY);
            } else {
                window.localStorage.setItem(RECENT_GUEST_ORDERS_KEY, JSON.stringify(next));
            }
        } catch {
            // Ignore storage errors.
        }
    }

    async function postJsonWithCsrf(url, body) {
        const headers = {
            'Content-Type': 'application/json',
            'Accept': 'application/json'
        };
        const csrf = getAntiForgeryToken();
        if (csrf) {
            headers['RequestVerificationToken'] = csrf;
        }
        const response = await fetch(url, {
            method: 'POST',
            credentials: 'same-origin',
            headers,
            body: JSON.stringify(body)
        });
        if (!response.ok) {
            throw new Error(`HTTP ${response.status}`);
        }
        return response.json();
    }

    function appendBdiTemplate(container, template, tokens, bdiClass) {
        container.textContent = '';
        const parts = String(template || '').split(/(__DATE__|__EMAIL__)/g);
        parts.forEach(part => {
            if (!part) return;
            if (part === '__DATE__' || part === '__EMAIL__') {
                const value = Object.prototype.hasOwnProperty.call(tokens, part) ? tokens[part] : '';
                const bdi = document.createElement('bdi');
                bdi.dir = 'ltr';
                if (bdiClass) bdi.className = bdiClass;
                bdi.textContent = value;
                container.appendChild(bdi);
            } else {
                container.appendChild(document.createTextNode(part));
            }
        });
    }

    function showClaimFeedback(kind, text) {
        const box = document.getElementById('claimModalFeedback');
        if (!box) return;
        box.classList.remove('d-none', 'lp-claim-feedback-success', 'lp-claim-feedback-error');
        box.classList.add(kind === 'success' ? 'lp-claim-feedback-success' : 'lp-claim-feedback-error');
        box.textContent = text;
    }

    function hideClaimFeedback() {
        const box = document.getElementById('claimModalFeedback');
        if (box) {
            box.classList.add('d-none');
            box.textContent = '';
        }
    }

    function stopResendCountdown() {
        if (resendTimer) {
            window.clearInterval(resendTimer);
            resendTimer = null;
        }
        resendSecondsLeft = 0;
    }

    function startResendCountdown(config, seconds) {
        stopResendCountdown();
        const resendBtn = document.getElementById('claimResendOtpBtn');
        if (!resendBtn) return;
        resendSecondsLeft = Math.max(0, Number(seconds) || 0);
        if (resendSecondsLeft <= 0) {
            resendBtn.disabled = false;
            resendBtn.textContent = config.i18n.resendCode;
            return;
        }
        resendBtn.disabled = true;
        resendBtn.textContent = formatTemplate(config.i18n.resendWait, { SECONDS: String(resendSecondsLeft) });
        resendTimer = window.setInterval(() => {
            resendSecondsLeft -= 1;
            if (resendSecondsLeft <= 0) {
                stopResendCountdown();
                resendBtn.disabled = false;
                resendBtn.textContent = config.i18n.resendCode;
            } else {
                resendBtn.textContent = formatTemplate(config.i18n.resendWait, { SECONDS: String(resendSecondsLeft) });
            }
        }, 1000);
    }

    function openClaimModal(config, claim) {
        const modalEl = document.getElementById('claimGuestOrderModal');
        if (!modalEl || typeof bootstrap === 'undefined' || !claim) return;

        activeClaim = claim;
        stopResendCountdown();
        hideClaimFeedback();

        const productEl = document.getElementById('claimModalProduct');
        const sandboxBadge = document.getElementById('claimModalSandboxBadge');
        const metaEl = document.getElementById('claimModalMeta');
        const step1 = document.getElementById('claimModalStep1');
        const step2 = document.getElementById('claimModalStep2');
        const step1Text = document.getElementById('claimModalStep1Text');
        const sendBtn = document.getElementById('claimSendOtpBtn');
        const otpInput = document.getElementById('claimOtpInput');
        const dismissBtn = document.getElementById('claimModalDismissBtn');

        if (productEl) {
            productEl.textContent = `${claim.productName || 'AnduinOS 2 Pro'} × ${claim.quantity || 1}`;
        }
        if (sandboxBadge) {
            sandboxBadge.classList.toggle('d-none', !claim.isSandbox);
        }
        if (metaEl) {
            const baseTemplate = claim.hasEmail && claim.maskedEmail
                ? config.i18n.orderMeta
                : config.i18n.orderMetaNoEmail;
            appendBdiTemplate(metaEl, baseTemplate, {
                __DATE__: claim.orderDate || '',
                __EMAIL__: claim.maskedEmail || ''
            }, '');
            if (claim.activeDevices > 0) {
                metaEl.appendChild(document.createTextNode(' · ' + formatTemplate(config.i18n.devicesActive, { COUNT: String(claim.activeDevices) })));
            }
        }
        if (step1Text) {
            if (!claim.hasEmail) {
                step1Text.textContent = config.i18n.step1NoEmail;
            } else if (claim.source === 'local') {
                appendBdiTemplate(step1Text, config.i18n.step1LocalHint, { __EMAIL__: claim.maskedEmail || '' }, 'fw-medium text-body');
            } else {
                appendBdiTemplate(step1Text, config.i18n.step1EmailMatch, { __EMAIL__: claim.maskedEmail || '' }, 'fw-medium text-body');
            }
        }
        if (sendBtn) {
            sendBtn.classList.toggle('d-none', !claim.hasEmail);
            sendBtn.disabled = false;
        }
        if (otpInput) {
            otpInput.value = '';
        }
        if (dismissBtn) {
            dismissBtn.classList.toggle('d-none', claim.source === 'none');
            dismissBtn.textContent = claim.source === 'local' ? config.i18n.notMine : dismissBtn.dataset.defaultLabel || dismissBtn.textContent;
        }
        if (step1) step1.classList.remove('d-none');
        if (step2) step2.classList.add('d-none');

        bootstrap.Modal.getOrCreateInstance(modalEl).show();
    }

    function removeClaimRowAndHideIfEmpty(orderId) {
        document.querySelectorAll(`[data-claim-order-row="${orderId}"]`).forEach(el => el.remove());
        const emailBanner = document.getElementById('emailMatchedClaimBanner');
        if (emailBanner && !emailBanner.querySelector('[data-claim-order-row]')) {
            emailBanner.classList.add('d-none');
        }
        const localBanner = document.getElementById('localGuestClaimBanner');
        if (localBanner && !localBanner.querySelector('[data-claim-order-row]')) {
            localBanner.classList.add('d-none');
        }
    }

    async function handleSendOtp(config, triggerBtn) {
        if (!activeClaim || !activeClaim.orderId) return;
        if (triggerBtn) triggerBtn.disabled = true;
        hideClaimFeedback();

        try {
            const data = await postJsonWithCsrf(config.sendOtpUrl, {
                orderId: Number(activeClaim.orderId),
                claimToken: activeClaim.claimToken || '',
                uiLocale: config.uiLocale || ''
            });
            if (data.success) {
                const step1 = document.getElementById('claimModalStep1');
                const step2 = document.getElementById('claimModalStep2');
                if (step1) step1.classList.add('d-none');
                if (step2) step2.classList.remove('d-none');
                showClaimFeedback('success', data.message || '');
                startResendCountdown(config, data.retryAfterSeconds || 60);
                const otpInput = document.getElementById('claimOtpInput');
                if (otpInput) otpInput.focus();
            } else {
                showClaimFeedback('error', data.message || config.i18n.genericError);
                if (data.status === 'CooldownActive' && data.retryAfterSeconds) {
                    const step1 = document.getElementById('claimModalStep1');
                    const step2 = document.getElementById('claimModalStep2');
                    if (step1) step1.classList.add('d-none');
                    if (step2) step2.classList.remove('d-none');
                    startResendCountdown(config, data.retryAfterSeconds);
                }
            }
        } catch {
            showClaimFeedback('error', config.i18n.genericError);
        } finally {
            if (triggerBtn && triggerBtn.id !== 'claimResendOtpBtn') {
                triggerBtn.disabled = false;
            } else if (triggerBtn && resendSecondsLeft <= 0) {
                triggerBtn.disabled = false;
            }
        }
    }

    async function handleVerifyOtp(config, triggerBtn) {
        if (!activeClaim || !activeClaim.orderId) return;
        const otpInput = document.getElementById('claimOtpInput');
        const code = otpInput ? otpInput.value.trim() : '';
        if (triggerBtn) triggerBtn.disabled = true;
        hideClaimFeedback();

        try {
            const data = await postJsonWithCsrf(config.verifyOtpUrl, {
                orderId: Number(activeClaim.orderId),
                otpCode: code
            });
            if (data.success) {
                if (activeClaim.transactionId) {
                    removeLocalGuestHints([activeClaim.transactionId]);
                }
                showClaimFeedback('success', data.message || '');
                window.setTimeout(() => window.location.reload(), 450);
            } else {
                showClaimFeedback('error', data.message || config.i18n.genericError);
                if (otpInput) otpInput.select();
            }
        } catch {
            showClaimFeedback('error', config.i18n.genericError);
        } finally {
            if (triggerBtn) triggerBtn.disabled = false;
        }
    }

    async function handleDismissClaim(config, orderId, transactionId) {
        if (transactionId) {
            removeLocalGuestHints([transactionId]);
        }
        try {
            await postJsonWithCsrf(config.dismissUrl, { orderId: Number(orderId) });
        } catch {
            // Even if network hiccups on clearing local hint, still hide row locally.
        }
        removeClaimRowAndHideIfEmpty(orderId);
        const modalEl = document.getElementById('claimGuestOrderModal');
        if (modalEl && typeof bootstrap !== 'undefined') {
            const instance = bootstrap.Modal.getInstance(modalEl);
            if (instance) instance.hide();
        }
    }

    function renderLocalHintBanner(config, hints, tokenByTxId) {
        const banner = document.getElementById('localGuestClaimBanner');
        const list = document.getElementById('localGuestClaimList');
        if (!banner || !list) return;

        const filtered = (hints || []).filter(h => !h.alreadyMatchedByUserEmail);
        if (filtered.length === 0) {
            banner.classList.add('d-none');
            return;
        }

        list.innerHTML = '';
        filtered.forEach(hint => {
            const row = document.createElement('div');
            row.className = 'lp-claim-order-row';
            row.dataset.claimOrderRow = String(hint.orderId);

            const info = document.createElement('div');
            info.className = 'min-w-0';

            const titleLine = document.createElement('div');
            titleLine.className = 'd-flex align-items-center flex-wrap gap-2';
            const title = document.createElement('span');
            title.className = 'fw-semibold';
            title.dir = 'ltr';
            title.textContent = `${hint.productName} × ${hint.quantity}`;
            titleLine.appendChild(title);

            if (hint.isSandbox) {
                const sb = document.createElement('span');
                sb.className = 'badge bg-warning text-dark';
                sb.textContent = config.i18n.sandbox;
                titleLine.appendChild(sb);
            }
            if (hint.activeDeviceCount > 0) {
                const dev = document.createElement('span');
                dev.className = 'badge bg-success-subtle text-success';
                dev.textContent = formatTemplate(config.i18n.devicesActive, { COUNT: String(hint.activeDeviceCount) });
                titleLine.appendChild(dev);
            }

            const meta = document.createElement('div');
            meta.className = 'small text-muted mt-1';
            const metaTemplate = hint.hasCheckoutEmail && hint.maskedEmail
                ? config.i18n.orderMeta
                : config.i18n.orderMetaNoEmail;
            appendBdiTemplate(meta, metaTemplate, {
                __DATE__: hint.orderDate || '',
                __EMAIL__: hint.maskedEmail || ''
            }, '');

            info.appendChild(titleLine);
            info.appendChild(meta);

            const actions = document.createElement('div');
            actions.className = 'd-flex align-items-center gap-2 flex-wrap';

            const verifyBtn = document.createElement('button');
            verifyBtn.type = 'button';
            verifyBtn.className = 'btn btn-primary btn-sm text-nowrap rounded-3 px-3';
            verifyBtn.textContent = config.i18n.verifyLink;
            verifyBtn.addEventListener('click', () => {
                openClaimModal(config, {
                    source: 'local',
                    orderId: hint.orderId,
                    transactionId: hint.transactionId,
                    claimToken: tokenByTxId.get(hint.transactionId) || '',
                    productName: hint.productName,
                    quantity: hint.quantity,
                    orderDate: hint.orderDate,
                    maskedEmail: hint.maskedEmail,
                    hasEmail: Boolean(hint.hasCheckoutEmail),
                    activeDevices: hint.activeDeviceCount || 0,
                    isSandbox: Boolean(hint.isSandbox)
                });
            });

            const clearBtn = document.createElement('button');
            clearBtn.type = 'button';
            clearBtn.className = 'lp-claim-ghost-btn text-nowrap';
            clearBtn.textContent = config.i18n.notMine;
            clearBtn.addEventListener('click', () => {
                handleDismissClaim(config, hint.orderId, hint.transactionId);
            });

            actions.appendChild(verifyBtn);
            actions.appendChild(clearBtn);

            row.appendChild(info);
            row.appendChild(actions);
            list.appendChild(row);
        });

        banner.classList.remove('d-none');
    }

    async function inspectLocalGuestHints(config) {
        const stored = loadRecentGuestHints();
        if (stored.length === 0) {
            return;
        }
        const tokenByTxId = new Map(stored.map(s => [s.transactionId, s.claimToken]));
        try {
            const data = await postJsonWithCsrf(config.inspectUrl, {
                hints: stored.map(s => ({
                    transactionId: s.transactionId,
                    claimToken: s.claimToken
                }))
            });
            if (Array.isArray(data.staleTransactionIds) && data.staleTransactionIds.length > 0) {
                removeLocalGuestHints(data.staleTransactionIds);
            }
            if (Array.isArray(data.hints) && data.hints.length > 0) {
                renderLocalHintBanner(config, data.hints, tokenByTxId);
                const filtered = data.hints.filter(h => !h.alreadyMatchedByUserEmail);
                const redeemAuto = document.getElementById('redeemCodeModal')?.dataset.lpAutoOpen === 'true';
                const emailClaimAuto = document.getElementById('emailClaimConfirmModal')?.dataset.lpAutoOpen === 'true';
                if (filtered.length > 0 &&
                    !config.hasLicenses &&
                    !config.autoOpenClaim &&
                    !redeemAuto &&
                    !emailClaimAuto &&
                    !document.querySelector('.modal.show')) {
                    const first = filtered[0];
                    openClaimModal(config, {
                        source: 'local',
                        orderId: first.orderId,
                        transactionId: first.transactionId,
                        claimToken: tokenByTxId.get(first.transactionId) || '',
                        productName: first.productName,
                        quantity: first.quantity,
                        orderDate: first.orderDate,
                        maskedEmail: first.maskedEmail,
                        hasEmail: Boolean(first.hasCheckoutEmail),
                        activeDevices: first.activeDeviceCount || 0,
                        isSandbox: Boolean(first.isSandbox)
                    });
                }
            }
        } catch {
            // Silently ignore transient failures while checking optional local hints.
        }
    }

    function applyPortalTab(tabName, updateUrl) {
        const normalized = VALID_TABS.has(tabName) ? tabName : 'licenses';
        document.querySelectorAll('[data-lp-tab-pane]').forEach(pane => {
            pane.classList.toggle('d-none', pane.dataset.lpTabPane !== normalized);
        });

        document.querySelectorAll('[data-lp-tab]').forEach(btn => {
            const isActive = btn.dataset.lpTab === normalized;
            btn.classList.toggle('active', isActive);
            btn.setAttribute('aria-selected', isActive ? 'true' : 'false');
        });

        if (updateUrl && window.history && window.history.replaceState) {
            const url = new URL(window.location.href);
            if (normalized === 'licenses') {
                url.searchParams.delete('tab');
            } else {
                url.searchParams.set('tab', normalized);
            }
            window.history.replaceState(null, '', url.toString());
        }
    }

    function jumpToLicenseCard(cardId) {
        applyPortalTab('licenses', true);
        const card = document.getElementById(cardId);
        if (!card) return;
        card.scrollIntoView({ behavior: 'smooth', block: 'center' });
        card.classList.remove('lp-license-highlight');
        void card.offsetWidth;
        card.classList.add('lp-license-highlight');
    }

    function copyText(text, button) {
        if (!text) return;
        const markCopied = () => {
            const copyIcon = button.querySelector('[data-lp-icon="copy"]');
            const checkIcon = button.querySelector('[data-lp-icon="check"]');
            const label = button.querySelector('[data-lp-copy-label]');
            const originalLabel = label ? label.dataset.lpOriginalLabel || label.textContent : null;
            if (label && !label.dataset.lpOriginalLabel) {
                label.dataset.lpOriginalLabel = label.textContent;
            }
            if (copyIcon) copyIcon.classList.add('d-none');
            if (checkIcon) checkIcon.classList.remove('d-none');
            if (label && button.dataset.lpCopiedText) {
                label.textContent = button.dataset.lpCopiedText;
            }

            window.setTimeout(() => {
                if (copyIcon) copyIcon.classList.remove('d-none');
                if (checkIcon) checkIcon.classList.add('d-none');
                if (label && originalLabel) {
                    label.textContent = originalLabel;
                }
            }, 1600);
        };

        if (navigator.clipboard && navigator.clipboard.writeText) {
            navigator.clipboard.writeText(text).then(markCopied).catch(() => fallbackCopy(text, markCopied));
        } else {
            fallbackCopy(text, markCopied);
        }
    }

    function fallbackCopy(text, onDone) {
        const textarea = document.createElement('textarea');
        textarea.value = text;
        textarea.style.position = 'fixed';
        textarea.style.opacity = '0';
        document.body.appendChild(textarea);
        textarea.select();
        try {
            document.execCommand('copy');
            onDone();
        } finally {
            document.body.removeChild(textarea);
        }
    }

    function toggleCodeVisibility(button) {
        const pill = button.closest('[data-lp-code-pill]');
        if (!pill) return;
        const display = pill.querySelector('[data-lp-code-display]');
        if (!display) return;

        const isRevealed = pill.dataset.lpRevealed === 'true';
        const nextRevealed = !isRevealed;
        pill.dataset.lpRevealed = nextRevealed ? 'true' : 'false';
        display.textContent = nextRevealed ? pill.dataset.lpFullCode : pill.dataset.lpMaskedCode;

        const showIcon = button.querySelector('[data-lp-icon="show"]');
        const hideIcon = button.querySelector('[data-lp-icon="hide"]');
        if (showIcon) showIcon.classList.toggle('d-none', nextRevealed);
        if (hideIcon) hideIcon.classList.toggle('d-none', !nextRevealed);
        button.setAttribute('aria-pressed', nextRevealed ? 'true' : 'false');
    }

    function openRenameModal(button) {
        const modalEl = document.getElementById('renameDeviceModal');
        if (!modalEl || typeof bootstrap === 'undefined') return;
        const licenseInput = modalEl.querySelector('#renameLicenseId');
        const activationInput = modalEl.querySelector('#renameActivationId');
        const nicknameInput = modalEl.querySelector('#renameNicknameInput');
        const hwSummary = modalEl.querySelector('#renameDeviceHardware');

        if (licenseInput) licenseInput.value = button.dataset.licenseId || '';
        if (activationInput) activationInput.value = button.dataset.activationId || '';
        if (nicknameInput) nicknameInput.value = button.dataset.currentNickname || '';
        if (hwSummary) hwSummary.textContent = button.dataset.hardwareSummary || '';

        const modal = bootstrap.Modal.getOrCreateInstance(modalEl);
        modal.show();
        modalEl.addEventListener('shown.bs.modal', () => {
            if (nicknameInput) {
                nicknameInput.focus();
                nicknameInput.select();
            }
        }, { once: true });
    }

    function openRemoveModal(button) {
        const modalEl = document.getElementById('removeDeviceModal');
        if (!modalEl || typeof bootstrap === 'undefined') return;
        const licenseInput = modalEl.querySelector('#removeLicenseId');
        const activationInput = modalEl.querySelector('#removeActivationId');
        const deviceNameEl = modalEl.querySelector('#removeDeviceName');
        const hwSummaryEl = modalEl.querySelector('#removeDeviceHardware');

        if (licenseInput) licenseInput.value = button.dataset.licenseId || '';
        if (activationInput) activationInput.value = button.dataset.activationId || '';
        if (deviceNameEl) deviceNameEl.textContent = button.dataset.deviceName || '';
        if (hwSummaryEl) hwSummaryEl.textContent = button.dataset.hardwareSummary || '';

        const modal = bootstrap.Modal.getOrCreateInstance(modalEl);
        modal.show();
    }

    function loadRecentDeliverySession() {
        const readKey = key => {
            try {
                const raw = window.sessionStorage.getItem(key);
                if (!raw) return null;
                const parsed = JSON.parse(raw);
                if (!parsed || !parsed.transactionId || !parsed.savedAt) return null;
                if (Date.now() - parsed.savedAt > RECENT_DELIVERY_TTL_MS) {
                    window.sessionStorage.removeItem(key);
                    return null;
                }
                return parsed;
            } catch {
                return null;
            }
        };
        return readKey(RECENT_DELIVERY_STORAGE_KEY) || readKey(PENDING_TX_STORAGE_KEY);
    }

    function openGuestCertificate(certificateUrl, transactionId, claimToken, licenseId) {
        if (!certificateUrl || !transactionId) return;
        const form = document.createElement('form');
        form.method = 'POST';
        form.action = certificateUrl;
        form.target = '_blank';
        form.style.display = 'none';

        const addField = (name, value) => {
            const input = document.createElement('input');
            input.type = 'hidden';
            input.name = name;
            input.value = value == null ? '' : String(value);
            form.appendChild(input);
        };

        const csrf = getAntiForgeryToken();
        if (csrf) addField('__RequestVerificationToken', csrf);
        addField('TransactionId', transactionId);
        addField('ClaimToken', claimToken || '');
        if (licenseId) addField('LicenseId', licenseId);

        document.body.appendChild(form);
        form.submit();
        document.body.removeChild(form);
    }

    async function initBenefitsDelivery() {
        const host = document.getElementById('benefitsDeliveryConfig');
        const card = document.getElementById('benefitsDeliveryCard');
        const defaultHero = document.getElementById('benefitsDefaultHero');
        const list = document.getElementById('benefitsDeliveryCodesList');
        if (!host || !card || !list) return;

        if (new URLSearchParams(window.location.search).get('purchased') !== 'true') {
            return;
        }

        const pending = loadRecentDeliverySession();
        if (!pending || !pending.transactionId) {
            return;
        }

        const d = host.dataset;
        const config = {
            statusUrl: d.statusUrl || '/Buy/OrderStatus',
            certificateUrl: d.certificateUrl || '/Buy/Certificate',
            myLicensesUrl: d.myLicensesUrl || '/MyLicenses',
            i18n: {
                copyCode: d.i18nCopyCode || 'Copy Code',
                copied: d.i18nCopied || 'Copied!',
                selectCopy: d.i18nSelectCopy || 'Select & Ctrl+C',
                viewCertificate: d.i18nViewCertificate || 'View Certificate',
                emailSent: d.i18nEmailSent || 'A copy has also been emailed to __EMAIL__.',
                emailRecorded: d.i18nEmailRecorded || 'Your order email (__EMAIL__) has been recorded. Email delivery may take a moment — please copy and save your code above.',
                emailFallback: d.i18nEmailFallback || 'Please copy and save your activation code above.',
                boundToAccount: d.i18nBoundToAccount || 'Linked to your Aiursoft account.',
                manageGuest: d.i18nManageGuest || 'Link Code & Manage Devices',
                manageBound: d.i18nManageBound || 'Manage Devices & Support'
            }
        };

        try {
            const data = await postJsonWithCsrf(config.statusUrl, {
                transactionId: pending.transactionId,
                claimToken: pending.claimToken || ''
            });
            if (!data || !data.fulfilled) {
                return;
            }

            const txBadge = document.getElementById('benefitsDeliveryTxBadge');
            if (txBadge) {
                txBadge.textContent = pending.transactionId;
                txBadge.classList.remove('d-none');
            }

            list.textContent = '';
            const licenseEntries = Array.isArray(data.licenses) && data.licenses.length > 0
                ? data.licenses
                : (Array.isArray(data.codes) ? data.codes.map(code => ({ id: 0, code })) : []);

            licenseEntries.forEach(entry => {
                const code = entry.code || '';
                const row = document.createElement('div');
                row.className = 'lp-delivery-code-row';

                const codeEl = document.createElement('code');
                codeEl.className = 'lp-delivery-code user-select-all';
                codeEl.dir = 'ltr';
                codeEl.textContent = code;

                const actions = document.createElement('div');
                actions.className = 'lp-delivery-actions';

                const copyBtn = document.createElement('button');
                copyBtn.type = 'button';
                copyBtn.className = 'btn lp-claim-primary-btn lp-delivery-copy-btn text-nowrap';
                const copyIcon = document.createElement('i');
                copyIcon.dataset.lucide = 'copy';
                const copyLabel = document.createElement('span');
                copyLabel.textContent = config.i18n.copyCode;
                copyBtn.appendChild(copyIcon);
                copyBtn.appendChild(copyLabel);
                copyBtn.addEventListener('click', () => {
                    const markDone = () => {
                        copyLabel.textContent = config.i18n.copied;
                        copyBtn.classList.add('lp-delivery-copy-done');
                        window.setTimeout(() => {
                            copyLabel.textContent = config.i18n.copyCode;
                            copyBtn.classList.remove('lp-delivery-copy-done');
                        }, 2000);
                    };
                    if (navigator.clipboard && navigator.clipboard.writeText) {
                        navigator.clipboard.writeText(code).then(markDone).catch(() => {
                            try {
                                fallbackCopy(code, markDone);
                            } catch {
                                copyLabel.textContent = config.i18n.selectCopy;
                            }
                        });
                    } else {
                        try {
                            fallbackCopy(code, markDone);
                        } catch {
                            copyLabel.textContent = config.i18n.selectCopy;
                        }
                    }
                });
                actions.appendChild(copyBtn);

                const certBtn = document.createElement('button');
                certBtn.type = 'button';
                certBtn.className = 'lp-claim-ghost-btn lp-delivery-cert-btn text-nowrap';
                certBtn.textContent = config.i18n.viewCertificate;
                certBtn.addEventListener('click', () => {
                    openGuestCertificate(config.certificateUrl, pending.transactionId, pending.claimToken || '', entry.id || 0);
                });
                actions.appendChild(certBtn);

                row.appendChild(codeEl);
                row.appendChild(actions);
                list.appendChild(row);
            });

            const emailEl = document.getElementById('benefitsDeliveryEmailStatus');
            if (emailEl) {
                const resolvedEmail = (data.customerEmail || pending.customerEmail || '').trim();
                if (data.emailSent && resolvedEmail) {
                    appendBdiTemplate(emailEl, config.i18n.emailSent, { __EMAIL__: resolvedEmail }, 'fw-medium text-body');
                } else if (resolvedEmail) {
                    appendBdiTemplate(emailEl, config.i18n.emailRecorded, { __EMAIL__: resolvedEmail }, 'fw-medium text-body');
                } else {
                    emailEl.textContent = config.i18n.emailFallback;
                }
                if (data.boundToAccount) {
                    emailEl.appendChild(document.createTextNode(' ' + config.i18n.boundToAccount));
                }
            }

            const manageLink = document.getElementById('benefitsDeliveryManageLink');
            const manageLabel = document.getElementById('benefitsDeliveryManageLinkLabel');
            if (manageLink) {
                manageLink.setAttribute('href', config.myLicensesUrl || '/MyLicenses');
            }
            if (manageLabel) {
                manageLabel.textContent = data.boundToAccount ? config.i18n.manageBound : config.i18n.manageGuest;
            }

            card.classList.remove('d-none');
            if (defaultHero) {
                defaultHero.classList.add('d-none');
            }
            if (window.lucide && typeof window.lucide.createIcons === 'function') {
                window.lucide.createIcons();
            }
        } catch {
            // Leave default Benefits hero visible on transient failure.
        }
    }

    async function initDashboardClaimRedirect() {
        const host = document.getElementById('dashboardClaimCheckConfig');
        if (!host) return;
        try {
            if (window.sessionStorage.getItem('anduinos_dashboard_claim_redirected') === '1') {
                return;
            }
        } catch {
            return;
        }
        const stored = loadRecentGuestHints();
        if (stored.length === 0) return;

        const inspectUrl = host.dataset.inspectUrl || '/MyLicenses/InspectLocalHints';
        const myLicensesUrl = host.dataset.myLicensesUrl || '/MyLicenses';
        try {
            const data = await postJsonWithCsrf(inspectUrl, {
                hints: stored.map(s => ({
                    transactionId: s.transactionId,
                    claimToken: s.claimToken
                }))
            });
            if (Array.isArray(data.staleTransactionIds) && data.staleTransactionIds.length > 0) {
                removeLocalGuestHints(data.staleTransactionIds);
            }
            if (Array.isArray(data.hints) && data.hints.length > 0) {
                window.sessionStorage.setItem('anduinos_dashboard_claim_redirected', '1');
                window.location.href = myLicensesUrl;
            }
        } catch {
            // Silently ignore transient failures while checking optional local hints.
        }
    }

    document.addEventListener('DOMContentLoaded', () => {
        initBenefitsDelivery();
        initDashboardClaimRedirect();

        if (document.querySelector('[data-lp-tab-pane]')) {
            const urlTab = new URLSearchParams(window.location.search).get('tab') || 'licenses';
            applyPortalTab(urlTab, false);
        }

        document.querySelectorAll('[data-lp-format-code]').forEach(input => {
            input.addEventListener('input', () => {
                const raw = input.value.toUpperCase().replace(/[^0-9A-Z]/g, '').slice(0, 20);
                const chunks = raw.match(/.{1,5}/g) || [];
                input.value = chunks.join('-');
            });
        });

        const redeemModal = document.getElementById('redeemCodeModal');
        if (redeemModal) {
            redeemModal.addEventListener('shown.bs.modal', () => {
                const input = redeemModal.querySelector('input[name="redeemCodeInput"]');
                if (input) input.focus();
            });
            if (redeemModal.dataset.lpAutoOpen === 'true' && window.bootstrap && window.bootstrap.Modal) {
                window.bootstrap.Modal.getOrCreateInstance(redeemModal).show();
            }
        }

        const emailClaimModal = document.getElementById('emailClaimConfirmModal');
        if (emailClaimModal && emailClaimModal.dataset.lpAutoOpen === 'true' && window.bootstrap && window.bootstrap.Modal) {
            window.bootstrap.Modal.getOrCreateInstance(emailClaimModal).show();
        }

        const claimConfig = getGuestClaimConfig();
        if (claimConfig) {
            const dismissBtn = document.getElementById('claimModalDismissBtn');
            if (dismissBtn && !dismissBtn.dataset.defaultLabel) {
                dismissBtn.dataset.defaultLabel = dismissBtn.textContent.trim();
            }

            const sendBtn = document.getElementById('claimSendOtpBtn');
            if (sendBtn) {
                sendBtn.addEventListener('click', () => handleSendOtp(claimConfig, sendBtn));
            }

            const resendBtn = document.getElementById('claimResendOtpBtn');
            if (resendBtn) {
                resendBtn.addEventListener('click', () => handleSendOtp(claimConfig, resendBtn));
            }

            const verifyBtn = document.getElementById('claimVerifyOtpBtn');
            if (verifyBtn) {
                verifyBtn.addEventListener('click', () => handleVerifyOtp(claimConfig, verifyBtn));
            }

            const otpInput = document.getElementById('claimOtpInput');
            if (otpInput) {
                otpInput.addEventListener('input', () => {
                    otpInput.value = otpInput.value.replace(/[^0-9]/g, '').slice(0, 6);
                });
                otpInput.addEventListener('keydown', e => {
                    if (e.key === 'Enter') {
                        e.preventDefault();
                        handleVerifyOtp(claimConfig, verifyBtn);
                    }
                });
            }

            const switchRedeemBtn = document.getElementById('claimSwitchToRedeemBtn');
            if (switchRedeemBtn && redeemModal && window.bootstrap && window.bootstrap.Modal) {
                switchRedeemBtn.addEventListener('click', () => {
                    const claimModalEl = document.getElementById('claimGuestOrderModal');
                    if (claimModalEl) {
                        const inst = bootstrap.Modal.getInstance(claimModalEl);
                        if (inst) inst.hide();
                    }
                    bootstrap.Modal.getOrCreateInstance(redeemModal).show();
                });
            }

            if (dismissBtn) {
                dismissBtn.addEventListener('click', () => {
                    if (activeClaim && activeClaim.orderId) {
                        handleDismissClaim(claimConfig, activeClaim.orderId, activeClaim.transactionId || '');
                    }
                });
            }

            const claimModalEl = document.getElementById('claimGuestOrderModal');
            if (claimModalEl) {
                claimModalEl.addEventListener('hidden.bs.modal', () => {
                    stopResendCountdown();
                });
            }

            if (claimConfig.autoOpenClaim) {
                const firstEmailClaimBtn = document.querySelector('#emailMatchedClaimBanner [data-lp-open-claim]');
                if (firstEmailClaimBtn) {
                    openClaimModal(claimConfig, {
                        source: 'email',
                        orderId: Number(firstEmailClaimBtn.dataset.orderId),
                        transactionId: '',
                        claimToken: '',
                        productName: firstEmailClaimBtn.dataset.productName || 'AnduinOS 2 Pro',
                        quantity: Number(firstEmailClaimBtn.dataset.quantity || 1),
                        orderDate: firstEmailClaimBtn.dataset.orderDate || '',
                        maskedEmail: firstEmailClaimBtn.dataset.maskedEmail || '',
                        hasEmail: firstEmailClaimBtn.dataset.hasEmail === 'true',
                        activeDevices: Number(firstEmailClaimBtn.dataset.activeDevices || 0),
                        isSandbox: firstEmailClaimBtn.dataset.isSandbox === 'true'
                    });
                }
            }

            inspectLocalGuestHints(claimConfig);
        }
    });

    document.addEventListener('click', event => {
        const tabBtn = event.target.closest('[data-lp-tab]');
        if (tabBtn) {
            applyPortalTab(tabBtn.dataset.lpTab, true);
            return;
        }

        const jumpBtn = event.target.closest('[data-lp-jump-license]');
        if (jumpBtn) {
            jumpToLicenseCard(jumpBtn.dataset.lpJumpLicense);
            return;
        }

        const copyBtn = event.target.closest('[data-lp-copy]');
        if (copyBtn) {
            copyText(copyBtn.dataset.lpCopy, copyBtn);
            return;
        }

        const toggleBtn = event.target.closest('[data-lp-toggle-code]');
        if (toggleBtn) {
            toggleCodeVisibility(toggleBtn);
            return;
        }

        const renameBtn = event.target.closest('[data-lp-rename-device]');
        if (renameBtn) {
            openRenameModal(renameBtn);
            return;
        }

        const removeBtn = event.target.closest('[data-lp-remove-device]');
        if (removeBtn) {
            openRemoveModal(removeBtn);
            return;
        }

        const openClaimBtn = event.target.closest('[data-lp-open-claim]');
        if (openClaimBtn) {
            const cfg = getGuestClaimConfig();
            if (cfg) {
                openClaimModal(cfg, {
                    source: openClaimBtn.dataset.claimSource || 'email',
                    orderId: Number(openClaimBtn.dataset.orderId),
                    transactionId: '',
                    claimToken: '',
                    productName: openClaimBtn.dataset.productName || 'AnduinOS 2 Pro',
                    quantity: Number(openClaimBtn.dataset.quantity || 1),
                    orderDate: openClaimBtn.dataset.orderDate || '',
                    maskedEmail: openClaimBtn.dataset.maskedEmail || '',
                    hasEmail: openClaimBtn.dataset.hasEmail === 'true',
                    activeDevices: Number(openClaimBtn.dataset.activeDevices || 0),
                    isSandbox: openClaimBtn.dataset.isSandbox === 'true'
                });
            }
            return;
        }

        const dismissClaimBtn = event.target.closest('[data-lp-dismiss-claim]');
        if (dismissClaimBtn) {
            const cfg = getGuestClaimConfig();
            if (cfg && dismissClaimBtn.dataset.orderId) {
                handleDismissClaim(cfg, Number(dismissClaimBtn.dataset.orderId), '');
            }
        }
    });
})();
