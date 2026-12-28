// The wallet library expects Node's `Buffer` as a global when it makes the QR code. It brings
// its own fill-in (@reown/appkit-polyfills), but marks it as free of side effects, so Vite
// leaves it out of the build.
import { Buffer } from "buffer";

(globalThis as { Buffer?: unknown }).Buffer ??= Buffer;
