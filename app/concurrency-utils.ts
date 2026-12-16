export async function mapWithConcurrency<T, R>(
  items: readonly T[],
  concurrency: number,
  worker: (item: T, index: number) => Promise<R>,
  options: {
    signal?: AbortSignal | undefined;
    onCompleted?: ((completed: number, total: number, index: number) => void) | undefined;
  } = {}
) {
  const results = new Array<R>(items.length);
  // One shared iterator hands each index out once; like an index check, it reads the current length every time.
  const pending = items.entries();
  let completed = 0;
  const throwIfAborted = () => {
    if (!options.signal?.aborted) return;
    const error = new Error('Sync stopped by the operator.');
    error.name = 'AbortError';
    throw error;
  };
  const run = async () => {
    for (;;) {
      throwIfAborted();
      const next = pending.next();
      if (next.done) return;
      const [index, item] = next.value;
      results[index] = await worker(item, index);
      throwIfAborted();
      completed++;
      options.onCompleted?.(completed, items.length, index);
    }
  };
  const workers = Array.from({length: Math.min(items.length, Math.max(1, Math.trunc(concurrency) || 1))}, () => run());
  await Promise.all(workers);
  return results;
}
