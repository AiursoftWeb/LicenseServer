(() => {
    let paddleInitialized = false;
    let pollTimer = null;
    let activeClaimToken = '';

    const PENDING_TX_STORAGE_KEY = 'anduinos_paddle_pending_tx';
    const PENDING_TX_TTL_MS = 15 * 60 * 1000;
    const POLL_DELAYS_MS = [1000, 1500, 1500, 2000, 2000, 2500, 2500, 3000, 3000, 3500, 4000, 4500, 5000, 5000];

    function generateClaimToken(fallbackToken) {
        if (window.crypto && typeof window.crypto.getRandomValues === 'function') {
            const bytes = new Uint8Array(32);
            window.crypto.getRandomValues(bytes);
            return Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
        }
        return fallbackToken || '';
    }

    function savePendingGuestTx(transactionId, claimToken) {
        if (!transactionId || !claimToken) {
            return;
        }
        try {
            window.sessionStorage.setItem(PENDING_TX_STORAGE_KEY, JSON.stringify({
                transactionId,
                claimToken,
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

    function getAntiForgeryToken() {
        const input = document.querySelector('input[name="__RequestVerificationToken"]');
        return input ? input.value : '';
    }

    function getConfig() {
        const host = document.getElementById('paddleCheckoutConfig');
        if (!host) {
            return null;
        }
        return {
            mode: host.dataset.paddleMode || 'account',
            token: host.dataset.paddleToken || '',
            priceId: host.dataset.paddlePriceId || '',
            environment: host.dataset.paddleEnvironment || 'Sandbox',
            userId: host.dataset.paddleUserId || '',
            userBindToken: host.dataset.paddleUserBindToken || '',
            email: host.dataset.paddleEmail || '',
            initialClaimToken: host.dataset.paddleClaimToken || '',
            statusUrl: host.dataset.paddleStatusUrl || '/MyLicenses/OrderStatus',
            myLicensesUrl: host.dataset.paddleMyLicensesUrl || '/MyLicenses',
            autoOpen: host.dataset.paddleAutoOpen === 'true'
        };
    }

    function showFulfillmentBanner(state, detailText) {
        const banner = document.getElementById('paddleFulfillmentBanner');
        const spinner = document.getElementById('paddleFulfillmentSpinner');
        const message = document.getElementById('paddleFulfillmentMessage');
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
    }

    function hideFulfillmentBanner() {
        const banner = document.getElementById('paddleFulfillmentBanner');
        if (banner) {
            banner.classList.add('d-none');
        }
    }

    function renderGuestDeliveryResult(transactionId, data) {
        const card = document.getElementById('paddleDeliveryResult');
        const list = document.getElementById('paddleDeliveryCodesList');
        const txBadge = document.getElementById('paddleDeliveryTransactionBadge');
        const emailBox = document.getElementById('paddleDeliveryEmailStatus');
        if (!card || !list) {
            showFulfillmentBanner('success', 'Your AnduinOS 2 Pro activation code has been issued!');
            return;
        }

        hideFulfillmentBanner();
        if (txBadge) {
            txBadge.textContent = transactionId || '';
        }

        list.innerHTML = '';
        const codes = Array.isArray(data.codes) ? data.codes : [];
        codes.forEach(code => {
            const row = document.createElement('div');
            row.className = 'd-flex align-items-center justify-content-between gap-3 p-3 bg-body-tertiary border rounded-3 flex-wrap';

            const codeEl = document.createElement('code');
            codeEl.className = 'fs-4 fw-bold text-body user-select-all';
            codeEl.textContent = code;

            const copyBtn = document.createElement('button');
            copyBtn.type = 'button';
            copyBtn.className = 'btn btn-outline-primary btn-sm';
            copyBtn.textContent = 'Copy Code';
            copyBtn.addEventListener('click', async () => {
                try {
                    await navigator.clipboard.writeText(code);
                    copyBtn.textContent = 'Copied!';
                    copyBtn.classList.remove('btn-outline-primary');
                    copyBtn.classList.add('btn-success');
                    window.setTimeout(() => {
                        copyBtn.textContent = 'Copy Code';
                        copyBtn.classList.remove('btn-success');
                        copyBtn.classList.add('btn-outline-primary');
                    }, 2000);
                } catch {
                    copyBtn.textContent = 'Select & Ctrl+C';
                }
            });

            row.appendChild(codeEl);
            row.appendChild(copyBtn);
            list.appendChild(row);
        });

        if (emailBox) {
            const parts = [];
            if (data.emailSent && data.customerEmail) {
                parts.push(`A copy has also been emailed to ${data.customerEmail}.`);
            } else if (data.customerEmail) {
                parts.push(`Your order email (${data.customerEmail}) has been recorded. Please copy and save your code above.`);
            } else {
                parts.push('Please copy and save your activation code above.');
            }
            if (data.boundToAccount) {
                parts.push('Linked to your Aiursoft account.');
            }
            emailBox.textContent = parts.join(' ');
        }

        card.classList.remove('d-none');
        card.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }

    function pollOrderFulfillment(config, transactionId, claimToken) {
        if (!transactionId) {
            showFulfillmentBanner('info', 'Payment completed. Waiting for confirmation...');
            if (config.mode !== 'guest') {
                window.setTimeout(() => window.location.reload(), 3000);
            }
            return;
        }

        if (config.mode === 'guest' && claimToken) {
            savePendingGuestTx(transactionId, claimToken);
        }

        if (pollTimer) {
            window.clearTimeout(pollTimer);
            pollTimer = null;
        }

        let attemptIndex = 0;

        showFulfillmentBanner(
            'info',
            `Payment received (${transactionId}). Issuing your activation code...`
        );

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
                            renderGuestDeliveryResult(transactionId, data);
                            return;
                        }
                        showFulfillmentBanner('success', 'Your AnduinOS 2 Pro activation code has been issued! Reloading...');
                        window.setTimeout(() => {
                            window.location.href = config.myLicensesUrl;
                        }, 800);
                        return;
                    }
                    if (data.found && data.status === 'FulfillmentFailed') {
                        clearPendingGuestTx();
                        showFulfillmentBanner(
                            'warning',
                            `Payment (${transactionId}) was recorded, but automatic license issuance requires review. Please refresh shortly or contact support with this transaction ID.`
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
                showFulfillmentBanner(
                    'warning',
                    `Payment (${transactionId}) completed. Confirmation is taking longer than expected — please check your email inbox shortly or contact support with this transaction ID.`
                );
            }
        };

        const initialDelay = POLL_DELAYS_MS[attemptIndex++];
        pollTimer = window.setTimeout(checkOnce, initialDelay);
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

        window.Paddle.Initialize({
            token: config.token,
            eventCallback: event => {
                if (!event || !event.name) {
                    return;
                }
                if (event.name === 'checkout.completed') {
                    const txId = event.data && (event.data.transaction_id || event.data.id);
                    pollOrderFulfillment(config, txId, activeClaimToken);
                }
            }
        });

        paddleInitialized = true;
        return true;
    }

    function openCheckout(config, forceGuest = false) {
        if (!ensureInitialized(config)) {
            showFulfillmentBanner('warning', 'Paddle checkout script is still loading. Please try again in a moment.');
            return;
        }

        clearPendingGuestTx();
        activeClaimToken = generateClaimToken(config.initialClaimToken);

        const customData = {
            environment: config.environment
        };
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

        window.Paddle.Checkout.open(options);
    }

    document.addEventListener('DOMContentLoaded', () => {
        const config = getConfig();
        if (!config) {
            return;
        }

        document.addEventListener('click', event => {
            const btn = event.target.closest('[data-paddle-buy-btn]');
            if (!btn) {
                return;
            }
            event.preventDefault();
            const forceGuest = btn.dataset.paddleForceGuest === 'true';
            openCheckout(config, forceGuest);
        });

        // Recover an in-flight or just-completed guest order if the buyer refreshed the page.
        if (config.mode === 'guest') {
            const pending = loadPendingGuestTx();
            if (pending) {
                activeClaimToken = pending.claimToken;
                pollOrderFulfillment(config, pending.transactionId, pending.claimToken);
            }
        }

        // Support Paddle Default Payment Links (?_ptxn=txn_...) automatically when Paddle.js loads.
        const hasPtxnParam = new URLSearchParams(window.location.search).has('_ptxn');
        if (config.autoOpen || hasPtxnParam) {
            const waitAndRun = triesLeft => {
                if (typeof window.Paddle !== 'undefined') {
                    if (hasPtxnParam) {
                        ensureInitialized(config);
                    } else if (config.autoOpen) {
                        openCheckout(config);
                    }
                } else if (triesLeft > 0) {
                    window.setTimeout(() => waitAndRun(triesLeft - 1), 250);
                }
            };
            waitAndRun(20);
        }
    });
})();
