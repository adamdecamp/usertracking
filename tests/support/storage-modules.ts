import {registerHooks} from 'node:module';

/**
 * Import this before a dynamic import of app/storage-session.ts or app/evidence-storage.ts. The storage modules use
 * extensionless relative imports (resolved by Next), which Node's ESM loader refuses: they are tried again with .ts.
 * The notices are a React component and are left out. The hooks apply to this test process only.
 */
registerHooks({
  resolve(specifier, context, nextResolve) {
    if (specifier.endsWith('/components/NotificationCenter'))
      return {url: 'data:text/javascript,export const notify=()=>undefined;', format: 'module', shortCircuit: true};
    try {
      return nextResolve(specifier, context);
    } catch (error) {
      if (
        specifier.startsWith('.') &&
        error instanceof Error &&
        'code' in error &&
        error.code === 'ERR_MODULE_NOT_FOUND'
      )
        return nextResolve(`${specifier}.ts`, context);
      throw error;
    }
  }
});
Object.assign(globalThis, {window: globalThis});
