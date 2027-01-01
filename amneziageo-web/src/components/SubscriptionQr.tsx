import { useId, useState } from "react"
import { useQuery } from "@tanstack/react-query"
import type { SubscriptionViews } from "@/api/subscription"
import { AppMark } from "@/components/AppMark"
import { Flag, Pick } from "@/components/fields"
import { QrSheet } from "@/components/QrSheet"
import { subscriptionSelection } from "@/components/subscriptionSelection"
import { xraySubscriptions } from "@/components/xrayLinks"
import { useText } from "@/i18n"
import { draw } from "@/qr"

type Choice = keyof SubscriptionViews

interface Props {
  views: SubscriptionViews
  initial: "awg" | "xray"
  name: string
  links?: string[]
  warning?: string
  locked?: boolean
  fix?: string | null
}

export function SubscriptionQr({ views, initial, name, links, warning, locked, fix }: Props) {
  const t = useText()
  const id = useId()
  const [choice, setChoice] = useState<Choice>(initial)
  const [format, setFormat] = useState("xray")
  const { selected, toggleAwg, toggleXray } = subscriptionSelection(views, initial, choice)
  const choices = xraySubscriptions(views.xray, links).filter((option) =>
    links?.length || option.format.startsWith("xray") || option.format.startsWith("happ"))
  const xray = choices.find((item) => item.format === format) ?? choices[0]
  const [activate, setActivate] = useState(false)
  const happ = selected === "xray" && xray.format.startsWith("happ")
  const url = selected === "xray" ? happ && activate ? xray.url + "&routing=onadd" : xray.url : views[selected]
  const suffix = selected === "xray" ? xray.format : selected
  const filename = suffix === initial ? name : name.replace(/\.png$/, "-" + suffix + ".png")
  const code = useQuery({
    queryKey: ["subscription-qr", url],
    queryFn: () => draw(url),
    enabled: Boolean(url),
    gcTime: 0,
  })
  const caption = t("clients.qrSubscription")
  if (!url) {
    return <QrSheet caption={caption} text="" picture={null} name={name} plain={false}
      note={t("clients.noSubscriptionProfiles")} t={t} />
  }

  return (
    <QrSheet caption={caption} text={url} picture={code.data ?? null} name={filename} plain={false}
      mark={selected === "xray" ? undefined : <AppMark what="subscriptionQr" />} warning={warning ?? (happ ? t("personal.happLimits") : undefined)} locked={locked} fix={fix}
      note={code.isPending ? <span className="min-h-12" aria-busy="true" /> : null} t={t}>
      <div className="space-y-3 px-4 pt-4">
        <fieldset className="flex min-w-0 flex-wrap gap-x-5 gap-y-2" aria-label={caption} disabled={locked}>
          <Flag id={id + "-awg"} caption="AmneziaWG" value={selected !== "xray"}
            disabled={selected === "xray" && toggleAwg === selected}
            readOnly={selected !== "xray" && toggleAwg === selected} onChange={() => setChoice(toggleAwg)} />
          <Flag id={id + "-xray"} caption="Xray" value={selected !== "awg"}
            disabled={selected === "awg" && toggleXray === selected}
            readOnly={selected !== "awg" && toggleXray === selected} onChange={() => setChoice(toggleXray)} />
        </fieldset>
        {happ && <Flag id={id + "-activate"} caption={t("personal.happActivate")} value={activate}
          disabled={locked} onChange={setActivate} />}
        {selected === "xray" && choices.length > 1 &&
          <Pick id={id} caption={t("xrayClient.format")} value={xray.format} disabled={locked} onChange={setFormat}>
            {choices.map((item) => <option key={item.format} value={item.format}>{item.name}</option>)}
          </Pick>}
      </div>
    </QrSheet>
  )
}
