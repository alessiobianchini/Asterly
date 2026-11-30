import {
  Bot,
  Brain,
  Code2,
  Cpu,
  FileText,
  MessageSquare,
  Palette,
  Search,
  Shield,
  ShieldAlert,
  Sparkles,
  Terminal,
  Wrench,
  type LucideIcon,
} from 'lucide-react'

const ICON_MAP: Record<string, LucideIcon> = {
  bot: Bot,
  brain: Brain,
  code: Code2,
  code2: Code2,
  cpu: Cpu,
  filetext: FileText,
  messagesquare: MessageSquare,
  palette: Palette,
  search: Search,
  shield: Shield,
  shieldalert: ShieldAlert,
  sparkles: Sparkles,
  terminal: Terminal,
  wrench: Wrench,
}

export interface BotAvatarProps {
  name: string
  avatarIcon?: string | null
  avatarColor?: string | null
  size?: 'sm' | 'md' | 'lg'
}

const SIZE_CLASSES: Record<'sm' | 'md' | 'lg', { container: string; icon: string; text: string }> = {
  sm: { container: 'h-6 w-6', icon: 'h-3.5 w-3.5', text: 'text-[10px]' },
  md: { container: 'h-8 w-8', icon: 'h-4 w-4', text: 'text-xs' },
  lg: { container: 'h-10 w-10', icon: 'h-5 w-5', text: 'text-sm' },
}

export function BotAvatar({ name, avatarIcon, avatarColor, size = 'md' }: BotAvatarProps) {
  const color = avatarColor?.trim() || '#6366f1'
  const normalizedIcon = avatarIcon?.trim().toLowerCase() ?? ''
  const IconComponent = ICON_MAP[normalizedIcon]
  const classes = SIZE_CLASSES[size]

  const initials = name
    .trim()
    .split(/\s+/)
    .slice(0, 2)
    .map((part) => part[0]?.toUpperCase() ?? '')
    .join('') || 'B'

  return (
    <span
      className={`inline-flex shrink-0 items-center justify-center rounded-full text-white shadow-xs ${classes.container}`}
      style={{ backgroundColor: color }}
      title={name}
      aria-hidden="true"
    >
      {IconComponent ? (
        <IconComponent className={classes.icon} />
      ) : (
        <span className={`font-semibold leading-none ${classes.text}`}>{initials}</span>
      )}
    </span>
  )
}
