'use client';
import {useEffect, useState, type RefObject} from 'react';
import {columnsPastEdge} from '../application/sideways-columns';

/**
 * Says when the User Directory has columns beyond its right edge, which a wide table on a laptop screen hides with
 * no other sign, and offers a button that scrolls to them. It updates as the table scrolls, resizes, or gains columns.
 */
export function SidewaysScrollHint({target}: {target: RefObject<HTMLElement | null>}) {
  const [hidden, setHidden] = useState(0);
  useEffect(() => {
    const element = target.current;
    if (!element) return;
    const update = () =>
      setHidden(
        columnsPastEdge(
          element.getBoundingClientRect().right,
          Array.from(element.querySelectorAll('thead th'), header => header.getBoundingClientRect().right)
        )
      );
    update();
    element.addEventListener('scroll', update, {passive: true});
    const observer = new ResizeObserver(update);
    observer.observe(element);
    const table = element.querySelector('table');
    if (table) observer.observe(table);
    return () => {
      element.removeEventListener('scroll', update);
      observer.disconnect();
    };
  }, [target]);
  if (!hidden) return null;
  return (
    <div className="sideways-hint" role="status">
      <span>
        {hidden} more column{hidden === 1 ? '' : 's'} to the right. Scroll the table sideways, or turn off columns you
        do not need under Columns.
      </span>
      <button
        type="button"
        onClick={() =>
          target.current?.scrollBy({left: Math.round(target.current.clientWidth * 0.8), behavior: 'smooth'})
        }
      >
        Show More Columns <span aria-hidden="true">→</span>
      </button>
    </div>
  );
}
