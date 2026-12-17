(() => {
    const VALID_TABS = new Set(['licenses', 'devices', 'orders']);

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

    document.addEventListener('DOMContentLoaded', () => {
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
        }
    });
})();
