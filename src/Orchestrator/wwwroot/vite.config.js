import { defineConfig } from 'vite';
import path, { resolve } from 'path';
import { nodePolyfills } from 'vite-plugin-node-polyfills';

export default defineConfig({
    // Base public path
    base: '/',

    // Node polyfills for browser — WalletConnect/AppKit's mobile relay path
    // references Buffer/process/global, which Vite does not inject by default.
    plugins: [
        nodePolyfills({
            globals: { Buffer: true, global: true, process: true },
            protocolImports: true
        })
    ],

    // Build configuration
    build: {
        outDir: 'dist',
        assetsDir: 'assets',

        // Disable sourcemaps in production to avoid exposing source code
        sourcemap: false,

        // CRITICAL: Multi-page app configuration
        // This tells Vite to process every page listed here; an HTML file that is not listed is not served
        rollupOptions: {
            input: {
                main: resolve(__dirname, 'index.html'),
                sign: resolve(__dirname, 'sign.html'),
                report: resolve(__dirname, 'report.html'),
                tos: resolve(__dirname, 'tos.html'),
            },
            output: {
                manualChunks: {
                    // Vendor chunk for dependencies
                    'vendor-ethers': ['ethers'],
                    'vendor-appkit': ['@reown/appkit', '@reown/appkit-adapter-ethers']
                }
            }
        },

        // Target modern browsers
        target: 'es2020',

        // Minification
        minify: 'terser',
        terserOptions: {
            compress: {
                // Strip noisy console methods in prod (keep console.error/warn for
                // observability). Leaking VM/node IDs and addresses in console.log
                // was a known issue prior to this change.
                pure_funcs: ['console.log', 'console.info', 'console.debug', 'console.trace'],
                drop_debugger: true
            }
        }
    },

    // Development server configuration
    server: {
        port: 3000,
        strictPort: false,

        // Proxy API requests to backend
        proxy: {
            '/api': {
                target: 'http://localhost:5050',
                changeOrigin: true,
                secure: false
            },
            '/ws': {
                target: 'ws://localhost:5050',
                ws: true
            }
        },

        // Hot Module Replacement
        hmr: {
            overlay: true
        }
    },

    // Preview server (for testing production build)
    preview: {
        port: 3000,
        strictPort: false,
        proxy: {
            '/api': {
                target: 'http://localhost:5050',
                changeOrigin: true,
                secure: false
            }
        }
    },

    // Resolve configuration
    resolve: {
        alias: {
            '@': path.resolve(__dirname, './src')
        }
    },

    // Optimize dependencies
    optimizeDeps: {
        include: [
            'ethers',
            '@reown/appkit',
            '@reown/appkit-adapter-ethers'
        ]
    },

    // Define global constants
    define: {
        // Can be overridden by environment variables
        __APP_VERSION__: JSON.stringify(process.env.npm_package_version || '2.0.0')
    }

    // NOTE: We removed the copy plugins because Vite will now handle
    // these files automatically through the multi-page input configuration.
    // Vite will:
    // 1. Process sign.html and bundle sign.js
    // 2. Process index.html (the landing page) and bundle its styles
    // 3. Process report.html and tos.html the same way
    // 4. Output all of them to dist/ with correct asset references
});