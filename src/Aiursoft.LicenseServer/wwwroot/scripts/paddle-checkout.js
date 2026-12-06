(() => {
    let paddleInitialized = false;
    let pollTimer = null;

    function getConfig() {
        const host = document.getElementById('paddleCheckoutConfig');
        if (!host) {
            return null;
        }
        return {
            token: host.dataset.paddleToken || '',
            priceId: host.dataset.paddlePriceId || '',
            environment: host.dataset.paddleEnvironment || 'Sandbox',
            userId: host.dataset.paddleUserId || '',
            email: host.dataset.paddleEmail || '',
            statusUrl: host.dataset.paddleStatusUrl || '/MyLicenses/OrderStatus',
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

    function pollOrderFulfillment(config, transactionId) {
        if (!transactionId) {
            showFulfillmentBanner('info', 'Payment completed. Refreshing your licenses shortly...');
            window.setTimeout(() => window.location.reload(), 3000);
            return;
        }

        if (pollTimer) {
            window.clearTimeout(pollTimer);
            pollTimer = null;
        }

        let attempts = 0;
        const maxAttempts = 20;

        showFulfillmentBanner(
            'info',
            `Payment received (${transactionId}). Waiting for verified Paddle webhook to issue your activation code...`
        );

        const checkOnce = async () => {
            attempts++;
            try {
                const url = `${config.statusUrl}?transactionId=${encodeURIComponent(transactionId)}`;
                const response = await fetch(url, {
                    method: 'GET',
                    credentials: 'same-origin',
                    headers: { 'Accept': 'application/json' }
                });
                if (response.ok) {
                    const data = await response.json();
                    if (data.fulfilled) {
                        showFulfillmentBanner('success', 'Your AnduinOS 2 Pro activation code has been issued! Reloading...');
                        window.setTimeout(() => {
                            window.location.href = '/MyLicenses';
                        }, 800);
                        return;
                    }
                    if (data.found && data.status === 'FulfillmentFailed') {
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

            if (attempts < maxAttempts) {
                pollTimer = window.setTimeout(checkOnce, 1500);
            } else {
                showFulfillmentBanner(
                    'warning',
                    `Payment (${transactionId}) completed. Webhook confirmation is still in progress — please refresh this page in a few seconds to view your new activation code.`
                );
            }
        };

        pollTimer = window.setTimeout(checkOnce, 1000);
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
                    pollOrderFulfillment(config, txId);
                }
            }
        });

        paddleInitialized = true;
        return true;
    }

    function openCheckout(config) {
        if (!ensureInitialized(config)) {
            showFulfillmentBanner('warning', 'Paddle checkout script is still loading. Please try again in a moment.');
            return;
        }

        const options = {
            items: [
                {
                    priceId: config.priceId,
                    quantity: 1
                }
            ],
            customData: {
                user_id: config.userId,
                environment: config.environment
            }
        };

        if (config.email) {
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
            openCheckout(config);
        });

        if (config.autoOpen) {
            const waitAndOpen = (triesLeft) => {
                if (typeof window.Paddle !== 'undefined') {
                    openCheckout(config);
                } else if (triesLeft > 0) {
                    window.setTimeout(() => waitAndOpen(triesLeft - 1), 250);
                }
            };
            waitAndOpen(20);
        }
    });
})();
