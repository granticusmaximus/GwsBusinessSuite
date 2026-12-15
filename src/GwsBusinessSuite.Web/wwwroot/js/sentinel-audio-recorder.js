// F-039: Browser MediaRecorder helper for Sentinel audio recording blocks (CSP-safe external script).
(function () {
    let mediaRecorder = null;
    let chunks = [];
    let startedAt = 0;

    window.gwsAudioRecorder = {
        isSupported: function () {
            return !!(navigator.mediaDevices && navigator.mediaDevices.getUserMedia && window.MediaRecorder);
        },

        start: async function () {
            if (!this.isSupported()) {
                throw new Error('Audio recording is not supported in this browser.');
            }
            const stream = await navigator.mediaDevices.getUserMedia({ audio: true });
            chunks = [];
            startedAt = Date.now();
            mediaRecorder = new MediaRecorder(stream);
            mediaRecorder.ondataavailable = function (event) {
                if (event.data && event.data.size > 0) chunks.push(event.data);
            };
            mediaRecorder.start();
            return true;
        },

        stop: function () {
            return new Promise(function (resolve, reject) {
                if (!mediaRecorder) {
                    resolve(null);
                    return;
                }
                const recorder = mediaRecorder;
                mediaRecorder = null;
                const durationSeconds = Math.max(1, Math.round((Date.now() - startedAt) / 1000));
                recorder.onstop = function () {
                    const tracks = recorder.stream ? recorder.stream.getTracks() : [];
                    tracks.forEach(function (t) { t.stop(); });
                    const mimeType = recorder.mimeType || 'audio/webm';
                    const blob = new Blob(chunks, { type: mimeType });
                    chunks = [];
                    const reader = new FileReader();
                    reader.onloadend = function () {
                        const result = typeof reader.result === 'string' ? reader.result : '';
                        const comma = result.indexOf(',');
                        resolve({
                            base64: comma >= 0 ? result.slice(comma + 1) : '',
                            mimeType: mimeType,
                            durationSeconds: durationSeconds
                        });
                    };
                    reader.onerror = function () { reject(new Error('Could not read recorded audio.')); };
                    reader.readAsDataURL(blob);
                };
                recorder.stop();
            });
        }
    };
})();
