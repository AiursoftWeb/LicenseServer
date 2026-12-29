(() => {
    let paddleInitialized = false;
    let pollTimer = null;
    let activeClaimToken = '';
    let lastCheckoutWasGuest = false;
    let activeRetryHandler = null;
    let activeTriggerButton = null;
    let buttonLoadingTimer = null;

    const PENDING_TX_STORAGE_KEY = 'anduinos_paddle_pending_tx';
    const RECENT_DELIVERY_STORAGE_KEY = 'anduinos_paddle_recent_delivery';
    const PENDING_TX_TTL_MS = 15 * 60 * 1000;
    const RECENT_GUEST_ORDERS_KEY = 'anduinos_recent_guest_orders';
    const RECENT_GUEST_ORDERS_TTL_MS = 7 * 24 * 60 * 60 * 1000;
    const MAX_RECENT_GUEST_ORDERS = 5;
    const POLL_DELAYS_MS = [1000, 1500, 1500, 2000, 2000, 2500, 2500, 3000, 3000, 3500, 4000, 4500, 5000, 5000];

    const DEFAULT_I18N = {
        pollingWithEmail: 'Payment received (__TX__). Issuing your activation code and emailing a copy to __EMAIL__. Refreshing or closing this page will not lose your code.',
        pollingNoEmail: 'Payment received (__TX__). Issuing your activation code and emailing a copy to your checkout email. Refreshing or closing this page will not lose your code.',
        waitingGeneric: 'Payment completed. Waiting for confirmation...',
        issuedReloadingWithEmail: 'Your AnduinOS 2 Pro activation code has been issued and emailed to __EMAIL__! Reloading...',
        issuedReloading: 'Your AnduinOS 2 Pro activation code has been issued! Reloading...',
        issuedSimple: 'Your AnduinOS 2 Pro activation code has been issued!',
        failedReview: 'Payment (__TX__) was recorded, but automatic license issuance requires review. Please retry shortly or contact support with this transaction ID.',
        timeoutWithEmail: 'Payment (__TX__) completed, but confirmation is taking longer than expected. Once issued, your code will also be emailed to __EMAIL__, and refreshing will not lose it. You can retry checking now or contact support with this transaction ID.',
        timeoutNoEmail: 'Payment (__TX__) completed, but confirmation is taking longer than expected. Please check your email inbox shortly, retry checking now, or contact support with this transaction ID.',
        scriptLoading: 'Paddle checkout script is still loading. Please try again in a moment.',
        retryCheck: 'Check Again'
    };

    function formatTemplate(template, vars) {
        return String(template || '').replace(/__([A-Z]+)__/g, (_, key) => {
            return Object.prototype.hasOwnProperty.call(vars, key) ? vars[key] : '';
        });
    }

    function generateClaimToken(fallbackToken) {
        if (window.crypto && typeof window.crypto.getRandomValues === 'function') {
            const bytes = new Uint8Array(32);
            window.crypto.getRandomValues(bytes);
            return Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
        }
        return fallbackToken || '';
    }

    function savePendingGuestTx(transactionId, claimToken, customerEmail) {
        if (!transactionId || !claimToken) {
            return;
        }
        try {
            window.sessionStorage.setItem(PENDING_TX_STORAGE_KEY, JSON.stringify({
                transactionId,
                claimToken,
                customerEmail: customerEmail || '',
                savedAt: Date.now()
            }));
        } catch {
            // sessionStorage may be unavailable in strict private browsing modes.
        }
    }

    function loadPendingGuestTx() {
        try {
            const raw = window.sessionStorage.getItem(PENDING_TX_STORAGE_KEY);
            if (!raw) {
                return null;
            }
            const parsed = JSON.parse(raw);
            if (!parsed || !parsed.transactionId || !parsed.claimToken || !parsed.savedAt) {
                return null;
            }
            if (Date.now() - parsed.savedAt > PENDING_TX_TTL_MS) {
                window.sessionStorage.removeItem(PENDING_TX_STORAGE_KEY);
                return null;
            }
            return parsed;
        } catch {
            return null;
        }
    }

    function clearPendingGuestTx() {
        try {
            window.sessionStorage.removeItem(PENDING_TX_STORAGE_KEY);
        } catch {
            // Ignore storage errors.
        }
    }

    // Stores ONLY { transactionId, claimToken, savedAt } (never plaintext codes or emails).
    function saveRecentGuestOrderHint(transactionId, claimToken) {
        if (!transactionId || !claimToken) {
            return;
        }
        try {
            const now = Date.now();
            let items = [];
            const raw = window.localStorage.getItem(RECENT_GUEST_ORDERS_KEY);
            if (raw) {
                const parsed = JSON.parse(raw);
                if (Array.isArray(parsed)) {
                    items = parsed.filter(item =>
                        item &&
                        typeof item.transactionId === 'string' &&
                        typeof item.claimToken === 'string' &&
                        typeof item.savedAt === 'number' &&
                        now - item.savedAt <= RECENT_GUEST_ORDERS_TTL_MS &&
                        item.transactionId !== transactionId);
                }
            }
            items.unshift({
                transactionId,
                claimToken,
                savedAt: now
            });
            window.localStorage.setItem(
                RECENT_GUEST_ORDERS_KEY,
                JSON.stringify(items.slice(0, MAX_RECENT_GUEST_ORDERS)));
        } catch {
            // Ignore storage errors in strict private browsing modes.
        }
    }

    function removeRecentGuestOrderHint(transactionId) {
        if (!transactionId) {
            return;
        }
        try {
            const raw = window.localStorage.getItem(RECENT_GUEST_ORDERS_KEY);
            if (!raw) {
                return;
            }
            const parsed = JSON.parse(raw);
            if (!Array.isArray(parsed)) {
                window.localStorage.removeItem(RECENT_GUEST_ORDERS_KEY);
                return;
            }
            const filtered = parsed.filter(item => item && item.transactionId !== transactionId);
            if (filtered.length === 0) {
                window.localStorage.removeItem(RECENT_GUEST_ORDERS_KEY);
            } else {
                window.localStorage.setItem(RECENT_GUEST_ORDERS_KEY, JSON.stringify(filtered));
            }
        } catch {
            // Ignore storage errors.
        }
    }

    function saveRecentDelivery(transactionId, claimToken, customerEmail) {
        if (!transactionId) {
            return;
        }
        try {
            window.sessionStorage.setItem(RECENT_DELIVERY_STORAGE_KEY, JSON.stringify({
                transactionId,
                claimToken: claimToken || '',
                customerEmail: customerEmail || '',
                savedAt: Date.now()
            }));
        } catch {
            // sessionStorage may be unavailable in strict private browsing modes.
        }
    }

    function getAntiForgeryToken() {
        const input = document.querySelector('input[name="__RequestVerificationToken"]');
        return input ? input.value : '';
    }

    function getConfig() {
        const host = document.getElementById('paddleCheckoutConfig');
        if (!host) {
            return null;
        }
        const d = host.dataset;
        return {
            mode: d.paddleMode || 'account',
            token: d.paddleToken || '',
            priceId: d.paddlePriceId || '',
            environment: d.paddleEnvironment || 'Sandbox',
            locale: (d.paddleLocale || '').trim(),
            uiLocale: (d.uiLocale || document.documentElement.lang || '').trim(),
            userId: d.paddleUserId || '',
            userBindToken: d.paddleUserBindToken || '',
            email: d.paddleEmail || '',
            initialClaimToken: d.paddleClaimToken || '',
            statusUrl: d.paddleStatusUrl || '/MyLicenses/OrderStatus',
            certificateUrl: d.paddleCertificateUrl || '/Buy/Certificate',
            myLicensesUrl: d.paddleMyLicensesUrl || '/MyLicenses',
            benefitsUrl: d.paddleBenefitsUrl || '/Benefits',
            autoOpen: d.paddleAutoOpen === 'true',
            i18n: {
                pollingWithEmail: d.i18nPollingWithEmail || DEFAULT_I18N.pollingWithEmail,
                pollingNoEmail: d.i18nPollingNoEmail || DEFAULT_I18N.pollingNoEmail,
                waitingGeneric: d.i18nWaitingGeneric || DEFAULT_I18N.waitingGeneric,
                issuedReloadingWithEmail: d.i18nIssuedReloadingWithEmail || DEFAULT_I18N.issuedReloadingWithEmail,
                issuedReloading: d.i18nIssuedReloading || DEFAULT_I18N.issuedReloading,
                issuedSimple: d.i18nIssuedSimple || DEFAULT_I18N.issuedSimple,
                failedReview: d.i18nFailedReview || DEFAULT_I18N.failedReview,
                timeoutWithEmail: d.i18nTimeoutWithEmail || DEFAULT_I18N.timeoutWithEmail,
                timeoutNoEmail: d.i18nTimeoutNoEmail || DEFAULT_I18N.timeoutNoEmail,
                scriptLoading: d.i18nScriptLoading || DEFAULT_I18N.scriptLoading,
                retryCheck: d.i18nRetryCheck || DEFAULT_I18N.retryCheck
            }
        };
    }

    function showFulfillmentBanner(state, detailText, retryCallback = null, retryLabel = '') {
        const banner = document.getElementById('paddleFulfillmentBanner');
        const spinner = document.getElementById('paddleFulfillmentSpinner');
        const message = document.getElementById('paddleFulfillmentMessage');
        const retryBtn = document.getElementById('paddleFulfillmentRetryBtn');
        if (!banner || !message) {
            return;
        }

        banner.classList.remove('d-none', 'alert-info', 'alert-success', 'alert-warning');
        if (state === 'success') {
            banner.classList.add('alert-success');
            if (spinner) spinner.classList.add('d-none');
        } else if (state === 'warning') {
            banner.classList.add('alert-warning');
            if (spinner) spinner.classList.add('d-none');
        } else {
            banner.classList.add('alert-info');
            if (spinner) spinner.classList.remove('d-none');
        }
        message.textContent = detailText;

        activeRetryHandler = typeof retryCallback === 'function' ? retryCallback : null;
        if (retryBtn) {
            if (activeRetryHandler) {
                if (retryLabel) {
                    retryBtn.textContent = retryLabel;
                }
                retryBtn.classList.remove('d-none');
            } else {
                retryBtn.classList.add('d-none');
            }
        }

        banner.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
    }

    function hideFulfillmentBanner() {
        const banner = document.getElementById('paddleFulfillmentBanner');
        if (banner) {
            banner.classList.add('d-none');
        }
        activeRetryHandler = null;
    }

    function redirectGuestToBenefits(config, transactionId, claimToken, data, fallbackEmail) {
        clearPendingGuestTx();
        if (data.boundToAccount) {
            removeRecentGuestOrderHint(transactionId);
        } else if (claimToken) {
            saveRecentGuestOrderHint(transactionId, claimToken);
        }
        saveRecentDelivery(transactionId, claimToken, (data.customerEmail || fallbackEmail || '').trim());
        showFulfillmentBanner('success', config.i18n.issuedSimple);
        const targetBase = config.benefitsUrl || '/Benefits';
        const sep = targetBase.includes('?') ? '&' : '?';
        window.location.href = `${targetBase}${sep}purchased=true`;
    }

    function pollOrderFulfillment(config, transactionId, claimToken, buyerEmail) {
        const effectiveEmail = (buyerEmail || '').trim();
        if (!transactionId) {
            showFulfillmentBanner('info', config.i18n.waitingGeneric);
            if (config.mode !== 'guest') {
                window.setTimeout(() => window.location.reload(), 3000);
            }
            return;
        }

        if (config.mode === 'guest' && claimToken) {
            savePendingGuestTx(transactionId, claimToken, effectiveEmail);
            saveRecentGuestOrderHint(transactionId, claimToken);
        }

        if (pollTimer) {
            window.clearTimeout(pollTimer);
            pollTimer = null;
        }

        let attemptIndex = 0;

        const pollingMsg = effectiveEmail
            ? formatTemplate(config.i18n.pollingWithEmail, { TX: transactionId, EMAIL: effectiveEmail })
            : formatTemplate(config.i18n.pollingNoEmail, { TX: transactionId });
        showFulfillmentBanner('info', pollingMsg);

        const retryNow = () => {
            pollOrderFulfillment(config, transactionId, claimToken, effectiveEmail);
        };

        const checkOnce = async () => {
            try {
                let response;
                if (config.mode === 'guest') {
                    const headers = {
                        'Content-Type': 'application/json',
                        'Accept': 'application/json'
                    };
                    const csrf = getAntiForgeryToken();
                    if (csrf) {
                        headers['RequestVerificationToken'] = csrf;
                    }
                    response = await fetch(config.statusUrl, {
                        method: 'POST',
                        credentials: 'same-origin',
                        headers,
                        body: JSON.stringify({
                            transactionId,
                            claimToken: claimToken || ''
                        })
                    });
                } else {
                    const url = `${config.statusUrl}?transactionId=${encodeURIComponent(transactionId)}`;
                    response = await fetch(url, {
                        method: 'GET',
                        credentials: 'same-origin',
                        headers: { 'Accept': 'application/json' }
                    });
                }

                if (response.ok) {
                    const data = await response.json();
                    if (data.fulfilled) {
                        if (config.mode === 'guest') {
                            redirectGuestToBenefits(config, transactionId, claimToken, data, effectiveEmail);
                            return;
                        }
                        const resolvedEmail = (data.customerEmail || effectiveEmail || '').trim();
                        const successMsg = resolvedEmail
                            ? formatTemplate(config.i18n.issuedReloadingWithEmail, { EMAIL: resolvedEmail })
                            : config.i18n.issuedReloading;
                        showFulfillmentBanner('success', successMsg);
                        window.setTimeout(() => {
                            window.location.href = config.myLicensesUrl;
                        }, 1200);
                        return;
                    }
                    if (data.found && data.status === 'FulfillmentFailed') {
                        clearPendingGuestTx();
                        showFulfillmentBanner(
                            'warning',
                            formatTemplate(config.i18n.failedReview, { TX: transactionId }),
                            retryNow,
                            config.i18n.retryCheck
                        );
                        return;
                    }
                }
            } catch {
                // Transient network error while polling; continue retrying until timeout.
            }

            if (attemptIndex < POLL_DELAYS_MS.length) {
                const nextDelay = POLL_DELAYS_MS[attemptIndex++];
                pollTimer = window.setTimeout(checkOnce, nextDelay);
            } else {
                const timeoutMsg = effectiveEmail
                    ? formatTemplate(config.i18n.timeoutWithEmail, { TX: transactionId, EMAIL: effectiveEmail })
                    : formatTemplate(config.i18n.timeoutNoEmail, { TX: transactionId });
                showFulfillmentBanner('warning', timeoutMsg, retryNow, config.i18n.retryCheck);
            }
        };

        const initialDelay = POLL_DELAYS_MS[attemptIndex++];
        pollTimer = window.setTimeout(checkOnce, initialDelay);
    }

    function clearButtonLoading() {
        if (buttonLoadingTimer) {
            window.clearTimeout(buttonLoadingTimer);
            buttonLoadingTimer = null;
        }
        if (!activeTriggerButton) {
            return;
        }
        const spinner = activeTriggerButton.querySelector('[data-paddle-btn-spinner]');
        if (spinner) {
            spinner.remove();
        }
        activeTriggerButton.disabled = false;
        activeTriggerButton.removeAttribute('aria-busy');
        activeTriggerButton = null;
    }

    function setButtonLoading(btn) {
        clearButtonLoading();
        if (!btn) {
            return;
        }
        activeTriggerButton = btn;
        btn.disabled = true;
        btn.setAttribute('aria-busy', 'true');
        const spinner = document.createElement('span');
        spinner.className = 'spinner-border spinner-border-sm me-2';
        spinner.setAttribute('role', 'status');
        spinner.setAttribute('aria-hidden', 'true');
        spinner.setAttribute('data-paddle-btn-spinner', 'true');
        btn.prepend(spinner);

        // Safety valve so the button never stays disabled if the overlay fails to emit an event.
        buttonLoadingTimer = window.setTimeout(() => {
            clearButtonLoading();
        }, 12000);
    }

    function ensureInitialized(config) {
        if (paddleInitialized) {
            return true;
        }
        if (typeof window.Paddle === 'undefined') {
            return false;
        }
        if (!config.token || !config.priceId) {
            return false;
        }

        if (config.environment.toLowerCase() === 'sandbox') {
            window.Paddle.Environment.set('sandbox');
        }

        const initOptions = {
            token: config.token,
            eventCallback: event => {
                if (!event || !event.name) {
                    return;
                }
                if (event.name === 'checkout.loaded' ||
                    event.name === 'checkout.closed' ||
                    event.name === 'checkout.error' ||
                    event.name === 'checkout.failed') {
                    clearButtonLoading();
                }
                if (event.name === 'checkout.completed') {
                    clearButtonLoading();
                    const txId = event.data && (event.data.transaction_id || event.data.id);
                    const eventEmail = event.data && event.data.customer && event.data.customer.email
                        ? String(event.data.customer.email).trim()
                        : '';
                    const buyerEmail = eventEmail || (!lastCheckoutWasGuest ? config.email : '');
                    pollOrderFulfillment(config, txId, activeClaimToken, buyerEmail);
                }
            }
        };
        if (config.locale) {
            initOptions.checkout = {
                settings: {
                    locale: config.locale
                }
            };
        }
        window.Paddle.Initialize(initOptions);

        paddleInitialized = true;
        return true;
    }

    function openCheckout(config, forceGuest = false, triggerBtn = null) {
        if (!ensureInitialized(config)) {
            showFulfillmentBanner('warning', config.i18n.scriptLoading);
            return;
        }

        setButtonLoading(triggerBtn);
        clearPendingGuestTx();
        lastCheckoutWasGuest = Boolean(forceGuest);
        activeClaimToken = generateClaimToken(config.initialClaimToken);

        const customData = {
            environment: config.environment
        };
        if (config.uiLocale) {
            customData.ui_locale = config.uiLocale;
        }
        if (!forceGuest && config.userId && config.userBindToken) {
            customData.user_id = config.userId;
            customData.user_bind_token = config.userBindToken;
        }
        if (activeClaimToken) {
            customData.claim_token = activeClaimToken;
        }

        const options = {
            items: [
                {
                    priceId: config.priceId,
                    quantity: 1
                }
            ],
            customData
        };

        if (!forceGuest && config.email) {
            options.customer = { email: config.email };
        }
        if (config.locale) {
            options.settings = { locale: config.locale };
        }

        try {
            window.Paddle.Checkout.open(options);
        } catch (err) {
            clearButtonLoading();
            const detail = err && err.message ? err.message : config.i18n.scriptLoading;
            showFulfillmentBanner('warning', detail);
        }
    }

    document.addEventListener('DOMContentLoaded', () => {
        const config = getConfig();
        if (!config) {
            return;
        }

        const retryBtn = document.getElementById('paddleFulfillmentRetryBtn');
        if (retryBtn) {
            retryBtn.addEventListener('click', () => {
                if (typeof activeRetryHandler === 'function') {
                    activeRetryHandler();
                }
            });
        }

        document.addEventListener('click', event => {
            const btn = event.target.closest('[data-paddle-buy-btn]');
            if (!btn || btn.disabled) {
                return;
            }
            event.preventDefault();
            const forceGuest = btn.dataset.paddleForceGuest === 'true';
            openCheckout(config, forceGuest, btn);
        });

        // Recover an in-flight or just-completed guest order if the buyer refreshed the page.
        if (config.mode === 'guest') {
            const pending = loadPendingGuestTx();
            if (pending) {
                activeClaimToken = pending.claimToken;
                pollOrderFulfillment(config, pending.transactionId, pending.claimToken, pending.customerEmail || '');
            }
        }

        // Eagerly initialize Paddle.js as soon as it finishes loading so clicking Buy opens faster,
        // and honor autoOpen / Default Payment Links (?_ptxn=txn_...).
        const hasPtxnParam = new URLSearchParams(window.location.search).has('_ptxn');
        const waitAndInit = triesLeft => {
            if (typeof window.Paddle !== 'undefined') {
                ensureInitialized(config);
                if (!hasPtxnParam && config.autoOpen) {
                    openCheckout(config);
                }
            } else if (triesLeft > 0) {
                window.setTimeout(() => waitAndInit(triesLeft - 1), 150);
            }
        };
        waitAndInit(40);
    });
})();
