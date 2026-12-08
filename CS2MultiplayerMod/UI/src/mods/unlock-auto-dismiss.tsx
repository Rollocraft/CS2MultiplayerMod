import { bindValue, trigger, useValue } from "cs2/api";
import { useLocalization } from "cs2/l10n";
import { Portal } from "cs2/ui";
import { CSSProperties, useEffect, useState } from "react";

type Entity = { index: number; version: number };

const inSession$ = bindValue<boolean>("cs2mp", "inSession", false);
const unlockedMilestone$ = bindValue<Entity>("milestone", "unlockedMilestone", { index: 0, version: 0 });
const unlockedSignatures$ = bindValue<Entity[]>("signatureBuildings", "unlockedSignatures", []);
const AUTO_DISMISS_MS = 10_000;

const styles: Record<string, CSSProperties> = {
    anchor: {
        position: "fixed",
        left: 0,
        top: 0,
        width: "100%",
        height: "100%",
        display: "flex",
        alignItems: "center",
        justifyContent: "flex-end",
        flexDirection: "column",
        paddingBottom: "72rem",
        boxSizing: "border-box",
        zIndex: 100000,
        pointerEvents: "none",
    },
    notice: {
        width: "330rem",
        maxWidth: "70%",
        overflow: "hidden",
        color: "#ffffff",
        fontSize: "13rem",
        textAlign: "center",
        backgroundColor: "rgba(24, 33, 51, 0.94)",
        border: "1rem solid rgba(157, 193, 222, 0.35)",
        borderRadius: "4rem",
        boxShadow: "0 8rem 24rem rgba(0, 0, 0, 0.42)",
    },
    text: {
        padding: "8rem 12rem 7rem",
    },
    track: {
        height: "3rem",
        backgroundColor: "rgba(255, 255, 255, 0.10)",
    },
    bar: {
        height: "100%",
        backgroundColor: "#72c8f0",
        transition: "width 120ms linear",
    },
};

const isSet = (entity?: Entity | null) => entity != null && (entity.index !== 0 || entity.version !== 0);

// The vanilla milestone and new-building dialogs block their local
// simulation-continue response until they are closed. In multiplayer, dismiss
// them after a short grace period so an AFK player cannot hold the whole session
// paused. The game shows the milestone first, then one queued building at a time;
// each dialog gets its own countdown.
export const UnlockAutoDismiss = () => {
    const { translate } = useLocalization();
    const inSession = useValue(inSession$);
    const milestone = useValue(unlockedMilestone$);
    const signatures = useValue(unlockedSignatures$);
    const [remainingMs, setRemainingMs] = useState(AUTO_DISMISS_MS);
    const isMilestone = isSet(milestone);
    const unlocked = isMilestone ? milestone : signatures?.[0];
    const unlockedIndex = unlocked?.index ?? 0;
    const unlockedVersion = unlocked?.version ?? 0;
    const active = inSession && isSet(unlocked);

    useEffect(() => {
        if (!active) return;

        const startedAt = Date.now();
        setRemainingMs(AUTO_DISMISS_MS);
        const interval = window.setInterval(() => {
            setRemainingMs(Math.max(0, AUTO_DISMISS_MS - (Date.now() - startedAt)));
        }, 100);
        const timeout = window.setTimeout(() => {
            window.clearInterval(interval);
            setRemainingMs(0);
            try {
                if (isMilestone) trigger("milestone", "clearUnlockedMilestone");
                else trigger("signatureBuildings", "removeUnlockedSignature");
            } catch (e) {
                console.warn("[cs2mp] Could not dismiss the unlock popup automatically.", e);
            }
        }, AUTO_DISMISS_MS);

        return () => {
            window.clearInterval(interval);
            window.clearTimeout(timeout);
        };
    }, [active, isMilestone, unlockedIndex, unlockedVersion]);

    if (!active) return null;

    const seconds = Math.max(1, Math.ceil(remainingMs / 1000));
    const message = (
        translate("CS2MP.UI.AutoContinueMilestone", "Continuing automatically in {0}s") ??
        "Continuing automatically in {0}s"
    ).replace("{0}", String(seconds));
    const progress = Math.max(0, Math.min(100, remainingMs / AUTO_DISMISS_MS * 100));

    return (
        <Portal>
            <div style={styles.anchor}>
                <div style={styles.notice}>
                    <div style={styles.text}>{message}</div>
                    <div style={styles.track}>
                        <div style={{ ...styles.bar, width: `${progress}%` }} />
                    </div>
                </div>
            </div>
        </Portal>
    );
};
