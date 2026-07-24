// Helper functions for Blazor UI interop
window.editorHelpers = {
    getEditorContent: function(elementId) {
        const element = document.getElementById(elementId);
        if (!element) {
            console.error(`Element with id '${elementId}' not found`);
            return '';
        }
        return element.innerHTML || '';
    },
    clearEditor: function(elementId) {
        const element = document.getElementById(elementId);
        if (element) {
            element.innerHTML = '';
        }
    },
    formatDoc: function(cmd, value = null) {
        document.execCommand(cmd, false, value);
    }
};

window.chatHelpers = {
    scrollToBottom: function(elementId) {
        setTimeout(() => {
            const element = document.getElementById(elementId);
            if (element) {
                element.scrollTop = element.scrollHeight;
            }
        }, 50);
    },
    copyToClipboard: async function(text) {
        try {
            await navigator.clipboard.writeText(text);
            window.uiHelpers.showToast('Copiado!', 'Texto copiado para a área de transferência.', 'success');
        } catch (err) {
            console.error('Erro ao copiar:', err);
        }
    }
};

window.uiHelpers = {
    showToast: function(title, message, type = 'info') {
        const container = document.getElementById('toastContainer');
        if (!container) return;

        const toastId = 'toast-' + Date.now();
        const iconMap = {
            success: 'bi-check-circle-fill text-success',
            danger: 'bi-x-circle-fill text-danger',
            warning: 'bi-exclamation-triangle-fill text-warning',
            info: 'bi-info-circle-fill text-primary'
        };

        const toastHtml = `
            <div id="${toastId}" class="toast align-items-center text-dark bg-white border-secondary-subtle show" role="alert" aria-live="assertive" aria-atomic="true">
                <div class="d-flex">
                    <div class="toast-body d-flex align-items-center gap-2">
                        <i class="bi ${iconMap[type] || iconMap.info} fs-5"></i>
                        <div>
                            <strong class="text-dark">${title}</strong>
                            <div class="small text-secondary">${message}</div>
                        </div>
                    </div>
                    <button type="button" class="btn-close me-2 m-auto" data-bs-dismiss="toast" aria-label="Close" onclick="document.getElementById('${toastId}').remove()"></button>
                </div>
            </div>
        `;

        container.insertAdjacentHTML('beforeend', toastHtml);
        setTimeout(() => {
            const el = document.getElementById(toastId);
            if (el) el.remove();
        }, 4000);
    }
};
