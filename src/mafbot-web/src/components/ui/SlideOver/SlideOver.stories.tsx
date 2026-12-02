import type { Meta, StoryObj } from '@storybook/react'
import { SlideOver } from './SlideOver'
import { useState } from 'react'
import { Plus, Settings, User, Mail, FolderOpen, X } from 'lucide-react'

const meta: Meta<typeof SlideOver> = {
  title: 'UI/SlideOver',
  component: SlideOver,
  parameters: {
    layout: 'centered',
    docs: {
      description: {
        component: 'Accessible slide-over panel (desktop) / full-screen modal (mobile) with focus trap, ESC close, and focus restoration.',
      },
    },
  },
  tags: ['autodocs'],
  argTypes: {
    isOpen: { control: 'boolean', description: 'Whether the slide-over is open' },
    onClose: { action: 'onClose', description: 'Callback when user requests close' },
    title: { control: 'text', description: 'Title for the slide-over (required for accessibility)' },
    description: { control: 'text', description: 'Optional description for accessibility' },
    size: {
      control: 'select',
      options: ['sm', 'md', 'lg', 'xl', 'full'],
      description: 'Size variant',
    },
    showCloseButton: { control: 'boolean', description: 'Whether to show the close button in header' },
    closeOnBackdropClick: { control: 'boolean', description: 'Whether clicking backdrop closes the slide-over' },
    className: { control: 'text', description: 'Custom className for the panel' },
    headerClassName: { control: 'text', description: 'Custom className for the header' },
    contentClassName: { control: 'text', description: 'Custom className for the content area' },
  },
}

export default meta
type Story = StoryObj<typeof SlideOver>

// Helper component for stories that need state
function SlideOverDemo({ title, size = 'lg', children }: { title: string; size?: 'sm' | 'md' | 'lg' | 'xl' | 'full'; children: React.ReactNode }) {
  const [isOpen, setIsOpen] = useState(false)
  return (
    <div>
      <button
        onClick={() => setIsOpen(true)}
        className="inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700"
      >
        Open {title}
      </button>
      <SlideOver
        isOpen={isOpen}
        onClose={() => setIsOpen(false)}
        title={title}
        size={size}
      >
        {children}
      </SlideOver>
    </div>
  )
}

export const Default: Story = {
  render: () => (
    <SlideOverDemo title="Default SlideOver" size="lg">
      <div className="space-y-4">
        <p className="text-slate-600">
          This is a standard slide-over panel. On desktop it appears as a side panel from the right.
          On mobile it becomes a full-screen modal with a backdrop.
        </p>
        <div className="rounded-lg border border-slate-200 bg-slate-50 p-4">
          <h4 className="font-medium text-slate-900 mb-2">Features</h4>
          <ul className="space-y-1 text-sm text-slate-600 list-disc list-inside">
            <li>Focus trap with Tab/Shift+Tab navigation</li>
            <li>ESC key to close</li>
            <li>Focus restoration on close</li>
            <li>Reduced motion support</li>
            <li>Portal rendering to body</li>
          </ul>
        </div>
        <div className="flex gap-2">
          <button className="inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700">
            <Settings className="h-4 w-4" /> Primary Action
          </button>
          <button className="inline-flex items-center gap-2 rounded-lg border border-slate-300 bg-white px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50">
            <X className="h-4 w-4" /> Cancel
          </button>
        </div>
      </div>
    </SlideOverDemo>
  ),
}

export const Small: Story = {
  render: () => (
    <SlideOverDemo title="Small Panel" size="sm">
      <div className="space-y-4">
        <p className="text-slate-600">Compact slide-over for simple confirmations or small forms.</p>
        <div className="rounded-lg border border-amber-200 bg-amber-50 p-4">
          <div className="flex items-center gap-3">
            <div className="flex-shrink-0 rounded-full bg-amber-100 p-2">
              <Mail className="h-5 w-5 text-amber-600" />
            </div>
            <div>
              <h4 className="font-medium text-amber-900">Confirm Action</h4>
              <p className="text-sm text-amber-700">Are you sure you want to send this notification?</p>
            </div>
          </div>
        </div>
        <div className="flex justify-end gap-2">
          <button className="inline-flex items-center gap-2 rounded-lg border border-slate-300 bg-white px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50">
            Cancel
          </button>
          <button className="inline-flex items-center gap-2 rounded-lg bg-amber-600 px-4 py-2 text-sm font-medium text-white hover:bg-amber-700">
            <Mail className="h-4 w-4" /> Send
          </button>
        </div>
      </div>
    </SlideOverDemo>
  ),
}

export const Medium: Story = {
  render: () => (
    <SlideOverDemo title="Medium Panel" size="md">
      <div className="space-y-4">
        <p className="text-slate-600">Medium-sized panel for forms with a few fields.</p>
        <form className="space-y-4">
          <div>
            <label htmlFor="name" className="block text-sm font-medium text-slate-700 mb-1">
              Name
            </label>
            <input
              id="name"
              type="text"
              className="w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900 placeholder:text-slate-400 focus:border-indigo-500 focus:outline-none focus:ring-2 focus:ring-indigo-500/20"
              placeholder="Enter name"
            />
          </div>
          <div>
            <label htmlFor="email" className="block text-sm font-medium text-slate-700 mb-1">
              Email
            </label>
            <input
              id="email"
              type="email"
              className="w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900 placeholder:text-slate-400 focus:border-indigo-500 focus:outline-none focus:ring-2 focus:ring-indigo-500/20"
              placeholder="Enter email"
            />
          </div>
          <div>
            <label htmlFor="role" className="block text-sm font-medium text-slate-700 mb-1">
              Role
            </label>
            <select
              id="role"
              className="w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none focus:ring-2 focus:ring-indigo-500/20"
            >
              <option value="">Select a role</option>
              <option value="admin">Administrator</option>
              <option value="editor">Editor</option>
              <option value="viewer">Viewer</option>
            </select>
          </div>
          <div className="flex justify-end gap-2 pt-2 border-t border-slate-200">
            <button type="button" className="inline-flex items-center gap-2 rounded-lg border border-slate-300 bg-white px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50">
              Cancel
            </button>
            <button type="submit" className="inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700">
              <Plus className="h-4 w-4" /> Create
            </button>
          </div>
        </form>
      </div>
    </SlideOverDemo>
  ),
}

export const Large: Story = {
  render: () => (
    <SlideOverDemo title="Large Panel" size="lg">
      <div className="space-y-6">
        <p className="text-slate-600">Large panel for complex forms or detailed views.</p>
        <div className="space-y-4">
          <div className="rounded-lg border border-slate-200 bg-white p-4">
            <h4 className="font-medium text-slate-900 mb-3 flex items-center gap-2">
              <User className="h-5 w-5 text-indigo-600" /> User Details
            </h4>
            <div className="grid gap-4 sm:grid-cols-2">
              <div>
                <label className="block text-xs font-medium text-slate-500 mb-1">Full Name</label>
                <p className="text-sm text-slate-900">Alex Morgan</p>
              </div>
              <div>
                <label className="block text-xs font-medium text-slate-500 mb-1">Email</label>
                <p className="text-sm text-slate-900">alex.morgan@example.com</p>
              </div>
              <div>
                <label className="block text-xs font-medium text-slate-500 mb-1">Role</label>
                <span className="inline-flex items-center rounded-full bg-indigo-100 px-2.5 py-0.5 text-xs font-medium text-indigo-800">
                  Administrator
                </span>
              </div>
              <div>
                <label className="block text-xs font-medium text-slate-500 mb-1">Status</label>
                <span className="inline-flex items-center rounded-full bg-emerald-100 px-2.5 py-0.5 text-xs font-medium text-emerald-800">
                  Active
                </span>
              </div>
            </div>
          </div>
          <div className="rounded-lg border border-slate-200 bg-white p-4">
            <h4 className="font-medium text-slate-900 mb-3 flex items-center gap-2">
              <FolderOpen className="h-5 w-5 text-indigo-600" /> Recent Activity
            </h4>
            <div className="space-y-3">
              {[
                { action: 'Created project "Website Redesign"', time: '2 hours ago' },
                { action: 'Updated task "API Integration"', time: '5 hours ago' },
                { action: 'Commented on "Design Review"', time: '1 day ago' },
              ].map((item, i) => (
                <div key={i} className="flex items-start gap-3 text-sm">
                  <div className="flex-shrink-0 w-2 h-2 mt-2 rounded-full bg-indigo-500" />
                  <div>
                    <p className="text-slate-900">{item.action}</p>
                    <p className="text-xs text-slate-500">{item.time}</p>
                  </div>
                </div>
              ))}
            </div>
          </div>
        </div>
        <div className="flex justify-end gap-2 pt-4 border-t border-slate-200">
          <button className="inline-flex items-center gap-2 rounded-lg border border-slate-300 bg-white px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50">
            Close
          </button>
          <button className="inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700">
            <Settings className="h-4 w-4" /> Edit Profile
          </button>
        </div>
      </div>
    </SlideOverDemo>
  ),
}

export const FullScreen: Story = {
  render: () => (
    <SlideOverDemo title="Full Screen" size="full">
      <div className="space-y-6 h-[calc(100vh-theme(spacing.16))] overflow-y-auto">
        <p className="text-slate-600">Full-width panel for complex workflows or multi-step processes.</p>
        <div className="rounded-lg border border-slate-200 bg-white p-6">
          <h4 className="font-medium text-slate-900 mb-4">Multi-step Wizard</h4>
          <div className="flex items-center gap-2 mb-6">
            {['Account', 'Profile', 'Preferences', 'Confirm'].map((step, i) => (
              <div key={step} className="flex items-center gap-2">
                <div className={`flex items-center justify-center w-8 h-8 rounded-full text-xs font-medium ${i < 2 ? 'bg-indigo-600 text-white' : 'bg-slate-200 text-slate-500'}`}>
                  {i + 1}
                </div>
                {i < 3 && <div className="hidden sm:block w-16 h-0.5 bg-slate-200" />}
                <span className={`hidden sm:block text-sm ${i < 2 ? 'text-indigo-600' : 'text-slate-500'}`}>{step}</span>
              </div>
            ))}
          </div>
          <div className="space-y-4">
            <h5 className="text-sm font-medium text-slate-700">Step 1: Account Information</h5>
            <div className="grid gap-4 sm:grid-cols-2">
              <div>
                <label className="block text-xs font-medium text-slate-500 mb-1">Username</label>
                <input type="text" className="w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none focus:ring-2 focus:ring-indigo-500/20" placeholder="username" />
              </div>
              <div>
                <label className="block text-xs font-medium text-slate-500 mb-1">Email</label>
                <input type="email" className="w-full rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900 focus:border-indigo-500 focus:outline-none focus:ring-2 focus:ring-indigo-500/20" placeholder="email@example.com" />
              </div>
            </div>
            <div className="flex justify-end gap-2 pt-4 border-t border-slate-200">
              <button className="inline-flex items-center gap-2 rounded-lg border border-slate-300 bg-white px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50">
                Cancel
              </button>
              <button className="inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700">
                Next <span className="hidden sm:inline">→</span>
              </button>
            </div>
          </div>
        </div>
      </div>
    </SlideOverDemo>
  ),
}

export const WithDescription: Story = {
  render: () => (
    <SlideOverDemo
      title="SlideOver with Description"
      size="md"
    >
      <div className="space-y-4">
        <p className="text-slate-600">This slide-over includes an optional description for accessibility.</p>
        <div className="rounded-lg border border-slate-200 bg-slate-50 p-4">
          <p className="text-sm text-slate-700">
            The description is announced to screen readers via <code>aria-describedby</code> and is visually hidden on small screens.
          </p>
        </div>
        <button className="inline-flex items-center gap-2 rounded-lg bg-indigo-600 px-4 py-2 text-sm font-medium text-white hover:bg-indigo-700">
          Got it
        </button>
      </div>
    </SlideOverDemo>
  ),
}

export const WithoutCloseButton: Story = {
  render: () => (
    <SlideOverDemo
      title="No Close Button"
      size="md"
    >
      <div className="space-y-4 text-center">
        <div className="flex-shrink-0 mx-auto rounded-full bg-rose-100 p-3">
          <Mail className="h-8 w-8 text-rose-600" />
        </div>
        <h4 className="font-medium text-slate-900">Delete Confirmation</h4>
        <p className="text-sm text-slate-600">This action cannot be undone. Please type "DELETE" to confirm.</p>
        <input
          type="text"
          className="w-full max-w-xs mx-auto rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm text-slate-900 text-center focus:border-indigo-500 focus:outline-none focus:ring-2 focus:ring-indigo-500/20"
          placeholder="Type DELETE to confirm"
        />
        <div className="flex justify-center gap-2">
          <button className="inline-flex items-center gap-2 rounded-lg border border-slate-300 bg-white px-4 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50">
            Cancel
          </button>
          <button className="inline-flex items-center gap-2 rounded-lg bg-rose-600 px-4 py-2 text-sm font-medium text-white hover:bg-rose-700" disabled>
            Delete
          </button>
        </div>
      </div>
    </SlideOverDemo>
  ),
}
