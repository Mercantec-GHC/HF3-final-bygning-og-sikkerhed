(() => {
    const screen = document.getElementById("status-screen");
    const icon = document.getElementById("status-icon");
    const title = document.getElementById("status-title");
    const message = document.getElementById("status-message");
    const details = document.getElementById("alarm-details");
    const acknowledgeButton = document.getElementById("acknowledge-button");
    const connectionStatus = document.getElementById("connection-status");
    const checkInForm = document.getElementById("check-in-form");
    const checkInPanel = document.getElementById("check-in-panel");
    const checkInButton = document.getElementById("check-in-button");
    const checkInStatus = document.getElementById("check-in-status");
    const pushStatus = document.getElementById("push-status");
    const workerNameInput = document.getElementById("worker-name");
    const beaconInput = document.getElementById("beacon-uuid");
    const beaconOptions = document.getElementById("available-beacons");
    const pushCheckbox = document.getElementById("enable-push");
    const checkoutButton = document.getElementById("checkout-button");

    let activeIncidentId = null;
    let checkedInPin = null;
    let activeShiftId = localStorage.getItem("activeShiftId") || null;
    let activeBeaconId = localStorage.getItem("activeBeaconId") || null;
    let hasCheckedIn = Boolean(activeShiftId);
    let knownWorkers = [];
    let alarmAudioContext = null;
    let alarmOscillator = null;
    let alarmGain = null;
    let alarmToneInterval = null;

    const serviceWorkerReady = window.isSecureContext && "serviceWorker" in navigator
        ? navigator.serviceWorker.register("/sw.js").catch(error => {
            console.error("Service Worker registration failed", error);
            return null;
        })
        : Promise.resolve(null);

    if (!window.isSecureContext) {
        if (pushStatus) pushStatus.textContent = "Push недоступен по HTTP";
        pushCheckbox.checked = false;
        pushCheckbox.disabled = true;
    }

    if ("serviceWorker" in navigator) {
        navigator.serviceWorker.addEventListener("message", event => {
            if (event.data?.type === "ALARM_PUSH") showAlarm(event.data.notification);
        });
    }

    async function prepareAlarmAudio() {
        if (!("AudioContext" in window)) return false;
        try {
            alarmAudioContext ??= new AudioContext();
            if (alarmAudioContext.state === "suspended") await alarmAudioContext.resume();
            return alarmAudioContext.state === "running";
        } catch (error) {
            console.error("Alarm audio could not be enabled", error);
            return false;
        }
    }

    async function startAlarmAudio() {
        if (!(await prepareAlarmAudio()) || alarmOscillator) return;

        alarmOscillator = alarmAudioContext.createOscillator();
        alarmGain = alarmAudioContext.createGain();
        alarmOscillator.type = "sawtooth";
        alarmOscillator.frequency.value = 760;
        alarmGain.gain.value = 0.08;
        alarmOscillator.connect(alarmGain);
        alarmGain.connect(alarmAudioContext.destination);
        alarmOscillator.start();
        let highTone = false;
        alarmToneInterval = window.setInterval(() => {
            highTone = !highTone;
            alarmOscillator?.frequency.setTargetAtTime(highTone ? 1040 : 680, alarmAudioContext.currentTime, 0.08);
        }, 500);
    }

    function stopAlarmAudio() {
        if (alarmToneInterval !== null) window.clearInterval(alarmToneInterval);
        alarmToneInterval = null;
        if (alarmGain && alarmAudioContext) {
            alarmGain.gain.setTargetAtTime(0, alarmAudioContext.currentTime, 0.03);
        }
        if (alarmOscillator) {
            alarmOscillator.stop();
            alarmOscillator.disconnect();
        }
        alarmOscillator = null;
        alarmGain = null;
        if ("vibrate" in navigator) navigator.vibrate(0);
    }

    function showSafeState(source = "") {
        stopAlarmAudio();
        screen.className = "safe";
        screen.setAttribute("aria-label", "Alt er sikkert");
        icon.textContent = "✓";
        title.textContent = hasCheckedIn ? "Du er checket ind" : "Alt er sikkert";
        const savedName = localStorage.getItem("activeWorkerName");
        message.textContent = source === ""
            ? (hasCheckedIn && savedName ? `Velkommen, ${savedName}` : "Ingen aktive alarmer")
            : `Alarm afsluttet (${source})`;
        details.textContent = hasCheckedIn && activeBeaconId
            ? `Beacon ID: ${activeBeaconId}`
            : "";
        acknowledgeButton.hidden = true;
        checkoutButton.hidden = !hasCheckedIn;
        checkInPanel.hidden = hasCheckedIn;
        activeIncidentId = null;
    }

    function showAlarm(notification) {
        const targetBeacon = notification.beaconId || notification.bleUuid;
        if (hasCheckedIn && activeBeaconId && targetBeacon
            && targetBeacon.toLowerCase() !== activeBeaconId.toLowerCase()) {
            return;
        }

        screen.className = "alarm";
        checkInPanel.hidden = true;
        checkoutButton.hidden = true;
        void startAlarmAudio();
        if ("vibrate" in navigator) navigator.vibrate([500, 200, 500, 200, 1000]);
        screen.setAttribute("aria-label", "Aktiv alarm");
        icon.textContent = "!";
        title.textContent = "ALARM";
        message.textContent = notification.workerName
            ? `${notification.workerName} – ${notification.eventType || "Fare registreret"}`
            : (notification.eventType || "Fare registreret");

        const values = [notification.deviceId, targetBeacon].filter(Boolean);
        details.textContent = values.length > 0 ? `Enhed: ${values.join(" · ")}` : "Forlad farezonen og kvitter, når du er i sikkerhed.";
        acknowledgeButton.hidden = notification.eventType === "BREACH_START";
        activeIncidentId = notification.incidentId || null;
        if (!acknowledgeButton.hidden) {
            acknowledgeButton.focus({ preventScroll: true });
        }
    }

    function base64UrlToBytes(value) {
        const base64 = value.replace(/-/g, "+").replace(/_/g, "/");
        const padded = base64.padEnd(base64.length + ((4 - (base64.length % 4)) % 4), "=");
        return Uint8Array.from(atob(padded), character => character.charCodeAt(0));
    }

    async function getPushSubscriptionSoft() {
        if (!window.isSecureContext) {
            return { subscription: null, status: "Push недоступен по HTTP" };
        }
        if (!pushCheckbox.checked) {
            return { subscription: null, status: "Push slået fra af bruger." };
        }
        if (!("Notification" in window) || !navigator.serviceWorker || !("PushManager" in window)) {
            return { subscription: null, status: "Push understøttes ikke af denne browser." };
        }

        try {
            let permission = Notification.permission;
            if (permission === "default") permission = await Notification.requestPermission();
            if (permission !== "granted") {
                return { subscription: null, status: "Push-tilladelse ikke givet; fortsætter uden push." };
            }

            const keyResponse = await fetch("/api/push/public-key");
            if (!keyResponse.ok) {
                return { subscription: null, status: `Push-nøgle ikke konfigureret (${keyResponse.status}); fortsætter uden push.` };
            }
            const { publicKey } = await keyResponse.json();
            const registration = await serviceWorkerReady;
            if (!registration) {
                return { subscription: null, status: "Service Worker kunne ikke startes; fortsætter uden push." };
            }

            let subscription = await registration.pushManager.getSubscription();
            if (!subscription) {
                subscription = await registration.pushManager.subscribe({
                    userVisibleOnly: true,
                    applicationServerKey: base64UrlToBytes(publicKey)
                });
            }
            return { subscription: subscription.toJSON(), status: "" };
        } catch (error) {
            console.error("Push subscription could not be created", error);
            return { subscription: null, status: error.message || "Push kunne ikke aktiveres; fortsætter uden push." };
        }
    }

    async function loadAvailableBeacons() {
        try {
            const response = await fetch("/api/shifts/beacons");
            if (!response.ok) throw new Error(`BLE-beacons kunne ikke indlæses (${response.status}).`);
            const beacons = await response.json();
            knownWorkers = beacons;
            beaconOptions.replaceChildren(...beacons.map(beacon => {
                const option = document.createElement("option");
                option.value = beacon.beaconId || beacon.bleBeaconUuid;
                option.label = beacon.fullName;
                return option;
            }));
            if (beacons.length === 0) {
                checkInStatus.textContent = "Indtast BLE Beacon ID (f.eks. WORKER-01 fra nRF Connect).";
            }
        } catch (error) {
            checkInStatus.textContent = error.message;
            console.error(error);
        }
    }

    async function checkIn(event) {
        event.preventDefault();
        if (!checkInForm.reportValidity()) return;

        void prepareAlarmAudio();
        checkInButton.disabled = true;
        checkInStatus.textContent = "Checker ind…";

        const pushResult = await getPushSubscriptionSoft();
        const pushSubscription = pushResult.subscription;
        const pushWarning = pushResult.status;

        try {
            const values = new FormData(checkInForm);
            const enteredBeacon = String(values.get("beaconId") || "").trim();
            const response = await fetch("/api/shifts/checkin", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({
                    fullName: values.get("fullName"),
                    pin: values.get("pin"),
                    beaconId: enteredBeacon || null,
                    bleBeaconUuid: enteredBeacon || null,
                    pushSubscription
                })
            });
            const result = await response.json();
            if (!response.ok) throw new Error(result.message || `Check-in mislykkedes (${response.status}).`);

            hasCheckedIn = true;
            checkedInPin = String(values.get("pin") || "");
            activeShiftId = String(result.shiftId || "");
            activeBeaconId = String(result.beaconId || result.bleBeaconUuid || enteredBeacon || "");
            if (activeShiftId) {
                localStorage.setItem("activeShiftId", activeShiftId);
                localStorage.setItem("activeWorkerName", String(result.fullName || ""));
                localStorage.setItem("activeBeaconId", activeBeaconId);
            }
            checkInPanel.hidden = true;
            checkoutButton.hidden = false;
            title.textContent = "Du er checket ind";
            message.textContent = `Velkommen, ${result.fullName}`;
            const pushSummary = pushWarning || (result.pushEnabled
                ? "Pushalarmer er aktiveret på denne enhed."
                : "Vagt startet uden pushalarmer.");
            details.textContent = activeBeaconId
                ? `Beacon: ${activeBeaconId} · ${pushSummary}`
                : pushSummary;
            if (pushStatus && pushWarning) pushStatus.textContent = pushWarning;
            checkInStatus.textContent = "";
            if ("vibrate" in navigator) navigator.vibrate(100);
        } catch (error) {
            checkInStatus.textContent = error.message;
            console.error("Check-in failed", error);
        } finally {
            checkInButton.disabled = false;
        }
    }

    async function checkOut() {
        if (!activeShiftId) return;
        checkoutButton.disabled = true;
        try {
            await fetch(`/api/shifts/${encodeURIComponent(activeShiftId)}/checkout`, { method: "POST" });
        } catch (error) {
            console.error("Check-out failed", error);
        } finally {
            localStorage.removeItem("activeShiftId");
            localStorage.removeItem("activeWorkerName");
            localStorage.removeItem("activeBeaconId");
            hasCheckedIn = false;
            activeShiftId = null;
            activeBeaconId = null;
            checkoutButton.disabled = false;
            showSafeState();
            void loadAvailableBeacons();
        }
    }

    async function acknowledgeAlarm() {
        acknowledgeButton.disabled = true;
        try {
            if (activeIncidentId) {
                const response = await fetch(`/api/incidents/${encodeURIComponent(activeIncidentId)}/ack`, {
                    method: "POST",
                    headers: {
                        "Content-Type": "application/json",
                        "X-Worker-Pin": checkedInPin || "",
                        "X-Shift-Id": activeShiftId || ""
                    },
                    body: JSON.stringify({ ackSource: "PHONE_PWA" })
                });

                if (!response.ok && response.status !== 404) {
                    throw new Error(`ACK failed: ${response.status}`);
                }
            }

            showSafeState("PWA");
        } catch (error) {
            message.textContent = "Kvittering kunne ikke sendes. Prøv igen.";
            console.error(error);
        } finally {
            acknowledgeButton.disabled = false;
        }
    }

    function setConnectionStatus(text) {
        connectionStatus.textContent = text;
    }

    acknowledgeButton.addEventListener("click", acknowledgeAlarm);
    checkoutButton.addEventListener("click", checkOut);
    checkInForm.addEventListener("submit", checkIn);
    workerNameInput.addEventListener("input", () => {
        const enteredName = workerNameInput.value.trim().toLowerCase();
        const match = knownWorkers.find(item => item.fullName.toLowerCase() === enteredName);
        if (match && !beaconInput.value.trim()) {
            beaconInput.value = match.beaconId || match.bleBeaconUuid || "";
        }
    });
    beaconInput.addEventListener("input", () => {
        checkInStatus.textContent = "";
    });
    loadAvailableBeacons();
    if (hasCheckedIn) {
        checkInPanel.hidden = true;
        checkoutButton.hidden = false;
        const savedName = localStorage.getItem("activeWorkerName");
        title.textContent = "Du er checket ind";
        message.textContent = savedName ? `Velkommen, ${savedName}` : "Aktiv vagt registreret";
        details.textContent = activeBeaconId
            ? `Beacon: ${activeBeaconId}${!window.isSecureContext ? " · Push недоступен по HTTP" : ""}`
            : (!window.isSecureContext ? "Push недоступен по HTTP" : "");
    }

    const isIosSafari = /iphone|ipad|ipod/i.test(navigator.userAgent)
        && /safari/i.test(navigator.userAgent)
        && !/crios|fxios|edgios/i.test(navigator.userAgent);
    if (isIosSafari && !window.navigator.standalone) {
        checkInStatus.textContent = "På iPhone: tryk Del → Føj til hjemmeskærm for hurtig adgang.";
    }

    const pushedAlarm = new URLSearchParams(window.location.search).get("push");
    if (pushedAlarm) {
        try {
            showAlarm(JSON.parse(pushedAlarm));
        } catch (error) {
            console.error("Could not read the push notification", error);
        }
        window.history.replaceState({}, document.title, window.location.pathname);
    }

    if (!window.signalR) {
        setConnectionStatus("SignalR-biblioteket kunne ikke indlæses");
        return;
    }

    const connection = new signalR.HubConnectionBuilder()
        .withUrl("/hubs/safety")
        .withAutomaticReconnect([0, 2000, 5000, 10000])
        .configureLogging(signalR.LogLevel.Warning)
        .build();

    connection.on("TriggerAlarm", showAlarm);
    connection.on("ClearAlarm", notification => showSafeState(notification?.source || "hardware"));
    connection.onreconnecting(() => setConnectionStatus("Forbindelse mistet – prøver igen…"));
    connection.onreconnected(async () => {
        setConnectionStatus("Forbundet");
        await connection.invoke("JoinSafetyChannel");
    });
    connection.onclose(() => setConnectionStatus("Ikke forbundet"));

    async function startConnection() {
        try {
            await connection.start();
            await connection.invoke("JoinSafetyChannel");
            setConnectionStatus("Forbundet");
        } catch (error) {
            setConnectionStatus("Forbindelse mislykkedes – prøver igen…");
            console.error(error);
            window.setTimeout(startConnection, 5000);
        }
    }

    startConnection();
})();
