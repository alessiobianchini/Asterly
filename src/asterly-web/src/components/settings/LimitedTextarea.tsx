import { useEffect, useRef, type ComponentProps } from 'react'

interface LimitedTextareaProps extends Omit<ComponentProps<'textarea'>, 'value' | 'maxLength' | 'ref'> {
  id: string
  value: string
  limit: number
}

/**
 * A textarea with a ceiling that never cuts text. The browser's own `maxLength` drops the end of a long paste without
 * a word, so the text stays whole here, the page says how far over it is, and the form cannot be submitted until it
 * fits (issue 1091). The count shows only near the limit.
 */
export function LimitedTextarea({ id, value, limit, ...rest }: LimitedTextareaProps) {
  const field = useRef<HTMLTextAreaElement>(null)
  const tooLong = value.length > limit
  const showCount = value.length >= limit * 0.9
  const countId = `${id}-count`

  useEffect(() => {
    field.current?.setCustomValidity(tooLong ? `Shorten this text to ${limit} characters or fewer.` : '')
  }, [tooLong, limit])

  return (
    <>
      <textarea
        {...rest}
        ref={field}
        id={id}
        value={value}
        aria-invalid={tooLong || undefined}
        aria-describedby={showCount ? countId : undefined}
      />
      {showCount && (
        <p id={countId} className={`mt-1 text-xs ${tooLong ? 'text-red-700' : 'text-slate-500'}`}>
          {value.length} of {limit} characters
        </p>
      )}
      {tooLong && (
        <p role="alert" className="text-xs text-red-700">
          Too long to save. Nothing was cut: shorten the text to fit.
        </p>
      )}
    </>
  )
}
