import { useMemo } from "react";
import type { VmTemplate } from "../deploy/deploySubmit";
import { UpgradeSection } from "./TemplateInspectSections";
import { lineChanges, templateChanges, type TemplateChange } from "./templateChanges";
import "./templateChanges.css";

/** What a new version changes in the published one, for its reviewer. */
export function TemplateChanges({ published, next }: { published: VmTemplate; next: VmTemplate }) {
    const changes = useMemo(() => templateChanges(published, next), [published, next]);
    // What its author wrote is also part of everything that runs, so that one starts closed.
    const authored = changes.some((c) => c.key === "roleCloudInit");
    return (
        <>
            <UpgradeSection template={next} />
            {changes.length === 0 && <p style={{ margin: 0, color: "var(--text-secondary)" }}>Nothing else is different from the published version.</p>}
            {changes.map((c) => <Change key={c.key} change={c} closed={authored && c.key === "cloudInitTemplate"} />)}
        </>
    );
}

function Change({ change, closed }: { change: TemplateChange; closed: boolean }) {
    const { label, before, after } = change;
    const lines = useMemo(() => lineChanges(change), [change]);
    const short = !`${before}${after}`.includes("\n") && before.length + after.length < 120;
    return (
        <details className="tpl-change" open={!closed}>
            <summary>
                <strong>{label}</strong>
                {!before && <span className="tpl-change-new">new</span>}
                {!after && <span className="tpl-change-gone">removed</span>}
                {lines && !short && before && after && (
                    <span className="tpl-change-count"><ins>+{lines.added}</ins> <del>−{lines.removed}</del></span>
                )}
            </summary>
            {short ? <p>{before && <del>{before}</del>} {after && <ins>{after}</ins>}</p>
                : !lines ? <p>Too much is different to compare it here. Please check it in the full template.</p>
                    : <Lines hunks={lines.hunks} />}
        </details>
    );
}

function Lines({ hunks }: Pick<NonNullable<ReturnType<typeof lineChanges>>, "hunks">) {
    return (
        <div className="tpl-lines" tabIndex={0} role="group" aria-label="Changed lines">
            {hunks.map((h, i) => (
                <div key={i}>
                    {i > 0 && <div className="tpl-line-gap">⋯</div>}
                    {h.lines.map((line, j) => {
                        const Tag = line[0] === "+" ? "ins" : line[0] === "-" ? "del" : "div";
                        return <Tag key={j}><span aria-hidden>{line[0] === "-" ? "−" : line[0] === "+" ? "+" : " "}</span>{line.slice(1) || " "}</Tag>;
                    })}
                </div>
            ))}
        </div>
    );
}
