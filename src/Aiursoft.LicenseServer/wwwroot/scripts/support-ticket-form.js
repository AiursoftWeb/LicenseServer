(() => {
    const form = document.querySelector('[data-lp-support-create-form]');
    if (!form) {
        return;
    }

    const techFields = document.getElementById('technicalTicketFields');
    const billingFields = document.getElementById('billingTicketFields');
    const cards = Array.from(form.querySelectorAll('[data-lp-category-card]'));
    const radios = Array.from(form.querySelectorAll('input[name="Category"]'));
    const submitBtn = form.querySelector('[data-lp-ticket-submit]');
    const billingAllowed = form.dataset.lpBillingAllowed === 'true';

    function sync() {
        const checked = radios.find(r => r.checked);
        const isBilling = checked ? checked.value === '1' : false;

        if (techFields) {
            techFields.classList.toggle('d-none', isBilling);
        }
        if (billingFields) {
            billingFields.classList.toggle('d-none', !isBilling);
        }
        cards.forEach(card => {
            const cardValue = card.dataset.lpCategoryCard;
            card.classList.toggle('is-selected', checked && checked.value === cardValue);
        });
        if (submitBtn) {
            submitBtn.disabled = isBilling && !billingAllowed;
        }
    }

    radios.forEach(r => r.addEventListener('change', sync));
    sync();
})();
