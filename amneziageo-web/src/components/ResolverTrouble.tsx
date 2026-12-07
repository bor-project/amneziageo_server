import { CopyCommand } from "@/components/CopyCommand"
import { asked } from "@/components/trouble"
import type { Trouble } from "@/components/trouble"
import { useText } from "@/i18n"
import type { TextKey } from "@/i18n"
import { shellWord } from "@/shell"

// The block that names what keeps the clients from the resolver of the panel, with the commands that mend it.
export function ResolverTrouble({ trouble, kept }: { trouble: Trouble | null; kept: TextKey }) {
  const t = useText()

  if (trouble === null) {
    return null
  }

  return (
    <div role="alert" className="mt-2 rounded-md border border-alarm-line bg-alarm-soft px-3 py-2 text-xs leading-relaxed wrap-anywhere text-alarm">
      {trouble.kind === "off" && (
        <>
          <div>{t("templates.troubleOff")}</div>
          <CopyCommand command="sudo amneziageo-server dns on" />
          <div className="mt-1 text-ink-soft">{t("dns.troubleOffMenu")}</div>
        </>
      )}
      {trouble.kind === "port" && <div>{t("templates.troublePort", { port: trouble.port })}</div>}
      {trouble.kind === "kept" && (
        <>
          <div>{t(kept, { names: trouble.names.join(", ") })}</div>
          <CopyCommand command="sudo amneziageo-server dns open" />
          <div className="mt-1 text-ink-soft">{t("dns.troubleKeptMenu")}</div>
          <div className="mt-1 text-ink-soft">{t("dns.troubleKeptHand")}</div>
          {trouble.names.map((name) => (
            <CopyCommand key={name} command={`sudo ufw allow in on ${shellWord(name)} to any port ${asked}`} />
          ))}
        </>
      )}
    </div>
  )
}
