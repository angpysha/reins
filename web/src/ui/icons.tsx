import type { ReactNode, SVGProps } from 'react'
import type { StatusIcon } from '../lib/status'

// Small inline icons (24×24, stroke = currentColor). No icon library: nothing to download.

type IconProps = SVGProps<SVGSVGElement> & { size?: number }

function Icon({ size = 16, children, className = '', ...rest }: IconProps & { children: ReactNode }) {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={2}
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden
      className={`shrink-0 ${className}`}
      {...rest}
    >
      {children}
    </svg>
  )
}

export const IconLogo = (p: IconProps) => <Icon {...p}><path d="M7 5v14M7 12h6a4 4 0 0 0 4-4V5M17 19l-3.5-7" /></Icon>
export const IconBranch = (p: IconProps) => <Icon {...p}><circle cx="6" cy="5" r="2" /><circle cx="6" cy="19" r="2" /><circle cx="18" cy="7" r="2" /><path d="M6 7v10M18 9c0 5-6 4-11.5 8.5" /></Icon>
export const IconFolder = (p: IconProps) => <Icon {...p}><path d="M3 6a1 1 0 0 1 1-1h5l2 3h9a1 1 0 0 1 1 1v9a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V6Z" /></Icon>
export const IconCopy = (p: IconProps) => <Icon {...p}><rect x="9" y="9" width="11" height="11" rx="2" /><path d="M5 15H4V5a1 1 0 0 1 1-1h10v1" /></Icon>
export const IconSearch = (p: IconProps) => <Icon {...p}><circle cx="11" cy="11" r="7" /><path d="m20 20-4-4" /></Icon>
export const IconKey = (p: IconProps) => <Icon {...p}><circle cx="8" cy="15" r="4" /><path d="m11 12 8-8M16 7l3 3" /></Icon>
export const IconCamera = (p: IconProps) => <Icon {...p}><path d="M4 8h3l2-3h6l2 3h3v11H4V8Z" /><circle cx="12" cy="13" r="3" /></Icon>

export const IconAlert = (p: IconProps) => <Icon {...p}><path d="M12 3 2 21h20L12 3Z" /><path d="M12 10v4M12 17.5v.5" /></Icon>
export const IconBan = (p: IconProps) => <Icon {...p}><circle cx="12" cy="12" r="9" /><path d="m6 6 12 12" /></Icon>
export const IconCheck = (p: IconProps) => <Icon {...p}><path d="M20 6 9 17l-5-5" /></Icon>
export const IconClock = (p: IconProps) => <Icon {...p}><circle cx="12" cy="12" r="9" /><path d="M12 7v5l3 2" /></Icon>
export const IconDot = (p: IconProps) => <Icon {...p}><circle cx="12" cy="12" r="4" /></Icon>
export const IconHelp = (p: IconProps) => <Icon {...p}><circle cx="12" cy="12" r="9" /><path d="M9.5 9.5a2.5 2.5 0 1 1 3.5 2.3c-.6.3-1 .9-1 1.6V14M12 17v.5" /></Icon>
export const IconHistory = (p: IconProps) => <Icon {...p}><path d="M4 12a8 8 0 1 0 2.5-5.8L4 8.5M4 4v4.5h4.5M12 8v4l3 2" /></Icon>
export const IconPause = (p: IconProps) => <Icon {...p}><circle cx="12" cy="12" r="9" /><path d="M10 9v6M14 9v6" /></Icon>
export const IconPlay = (p: IconProps) => <Icon {...p}><path d="M7 4.5v15l12-7.5L7 4.5Z" /></Icon>
export const IconX = (p: IconProps) => <Icon {...p}><path d="M18 6 6 18M6 6l12 12" /></Icon>

const byName: Record<StatusIcon, (p: IconProps) => ReactNode> = {
  alert: IconAlert,
  ban: IconBan,
  check: IconCheck,
  clock: IconClock,
  dot: IconDot,
  help: IconHelp,
  history: IconHistory,
  pause: IconPause,
  play: IconPlay,
  x: IconX,
}

export function StatusGlyph({ icon, ...rest }: IconProps & { icon: StatusIcon }) {
  const Glyph = byName[icon]
  return <Glyph {...rest} />
}
