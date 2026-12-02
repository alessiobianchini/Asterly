import { useState, type FormEvent } from 'react'
import { describe, expect, it, vi } from 'vitest'
import { fireEvent, render, screen } from '@testing-library/react'
import {
  FormActions,
  FormField,
  FormSection,
  SectionedForm,
} from './SectionedForm'

describe('SectionedForm', () => {
  it('renders form header, error alert, sections, fields, and submits', () => {
    const onSubmit = vi.fn((e: FormEvent<HTMLFormElement>) => e.preventDefault())
    const onCancel = vi.fn()

    render(
      <SectionedForm
        title="Create Bot"
        description="Configure your assistant."
        error="Bot name is already taken."
        onSubmit={onSubmit}
      >
        <FormSection title="Identity" description="Basic details">
          <FormField label="Bot Name" htmlFor="bot-name" required hint="2-32 chars">
            <input id="bot-name" type="text" defaultValue="Architect" />
          </FormField>
        </FormSection>
        <FormActions submitLabel="Save Bot" onCancel={onCancel} />
      </SectionedForm>,
    )

    expect(screen.getByRole('heading', { name: 'Create Bot' })).toBeInTheDocument()
    expect(screen.getByText('Configure your assistant.')).toBeInTheDocument()
    expect(screen.getByRole('alert')).toHaveTextContent('Bot name is already taken.')
    expect(screen.getByRole('region', { name: 'Identity' })).toBeInTheDocument()
    expect(screen.getByText('Basic details')).toBeInTheDocument()
    expect(screen.getByLabelText(/Bot Name/)).toHaveValue('Architect')
    expect(screen.getByText('2-32 chars')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    expect(onCancel).toHaveBeenCalledTimes(1)

    fireEvent.click(screen.getByRole('button', { name: 'Save Bot' }))
    expect(onSubmit).toHaveBeenCalledTimes(1)
  })

  it('supports compound component aliases on SectionedForm', () => {
    render(
      <SectionedForm>
        <SectionedForm.Section title="General">
          <SectionedForm.Field label="Title" htmlFor="title-input" error="Required">
            <input id="title-input" type="text" />
          </SectionedForm.Field>
        </SectionedForm.Section>
        <SectionedForm.Actions submitLabel="Create" />
      </SectionedForm>,
    )

    expect(screen.getByRole('region', { name: 'General' })).toBeInTheDocument()
    expect(screen.getByRole('alert')).toHaveTextContent('Required')
    expect(screen.getByRole('button', { name: 'Create' })).toBeInTheDocument()
  })

  it('toggles uncontrolled collapsible sections with aria-expanded', () => {
    render(
      <SectionedForm>
        <FormSection title="Advanced" collapsible defaultOpen={false}>
          <input aria-label="Override URL" type="url" />
        </FormSection>
      </SectionedForm>,
    )

    const toggle = screen.getByRole('button', { name: /Advanced/i })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByLabelText('Override URL')).not.toBeInTheDocument()

    fireEvent.click(toggle)
    expect(toggle).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByLabelText('Override URL')).toBeInTheDocument()

    fireEvent.click(toggle)
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByLabelText('Override URL')).not.toBeInTheDocument()
  })

  it('supports controlled collapsible sections', () => {
    function ControlledExample() {
      const [open, setOpen] = useState(false)
      return (
        <SectionedForm>
          <FormSection
            title="Overrides"
            collapsible
            open={open}
            onOpenChange={setOpen}
          >
            <input aria-label="Model ID" type="text" />
          </FormSection>
        </SectionedForm>
      )
    }

    render(<ControlledExample />)
    const toggle = screen.getByRole('button', { name: /Overrides/i })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')

    fireEvent.click(toggle)
    expect(toggle).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByLabelText('Model ID')).toBeInTheDocument()
  })

  it('disables submit and shows submitting label when isSubmitting is true', () => {
    render(
      <SectionedForm isSubmitting>
        <FormSection title="Details">
          <FormField label="Name" htmlFor="name-input">
            <input id="name-input" type="text" />
          </FormField>
        </FormSection>
        <FormActions
          submitLabel="Save"
          submittingLabel="Saving..."
          onCancel={vi.fn()}
        />
      </SectionedForm>,
    )

    const submitBtn = screen.getByRole('button', { name: 'Saving...' })
    expect(submitBtn).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Cancel' })).toBeDisabled()
  })

  it('supports plain variant, custom actions, and leading slot', () => {
    render(
      <SectionedForm variant="plain">
        <FormSection title="Section A" variant="plain" badge="Optional">
          <p>Section content</p>
        </FormSection>
        <FormActions leading={<label><input type="checkbox" /> Set default</label>} sticky>
          <button type="submit">Apply</button>
        </FormActions>
      </SectionedForm>,
    )

    expect(screen.getByText('Optional')).toBeInTheDocument()
    expect(screen.getByText('Section content')).toBeInTheDocument()
    expect(screen.getByLabelText('Set default')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Apply' })).toBeInTheDocument()
  })
})
