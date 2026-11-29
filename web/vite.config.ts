import { defineConfig, loadEnv } from 'vite';
import preact from '@preact/preset-vite';
import { VitePWA } from 'vite-plugin-pwa';

// dev: /api и /health проксируются на бэкенд (по умолчанию http://localhost:5091, переопределить — VITE_API_TARGET).
// prod: сайт и API на одном домене (aiguide.bocmenden.ru), прокси не нужен.
export default defineConfig(({ mode }) => {
  const env = loadEnv(mode, '.', '');
  const target = env.VITE_API_TARGET || 'http://localhost:5091';
  return {
    plugins: [
      preact(),
      VitePWA({
        registerType: 'autoUpdate',
        includeAssets: ['ottis.png', 'icons/apple-touch-icon.png', 'icons/favicon-64.png'],
        manifest: {
          name: 'Оттиск — история оставляет след',
          short_name: 'Оттиск',
          description: 'ИИ-гид по Великому Новгороду: история места рядом с тобой, справки и маршруты.',
          lang: 'ru',
          start_url: '/',
          scope: '/',
          display: 'standalone',
          orientation: 'portrait',
          background_color: '#f4ebe0',
          theme_color: '#f4ebe0',
          icons: [
            { src: 'icons/icon-192.png', sizes: '192x192', type: 'image/png' },
            { src: 'icons/icon-512.png', sizes: '512x512', type: 'image/png' },
            { src: 'icons/maskable-512.png', sizes: '512x512', type: 'image/png', purpose: 'maskable' },
          ],
        },
        workbox: {
          // офлайн-оболочка: статика приложения; API никогда не кэшируем
          globPatterns: ['**/*.{js,css,html,png,jpg,svg,webp,woff2}'],
          navigateFallback: '/index.html',
          navigateFallbackDenylist: [/^\/api\//, /^\/health/],
          runtimeCaching: [
            { urlPattern: /^https:\/\/fonts\.(googleapis|gstatic)\.com\//, handler: 'StaleWhileRevalidate', options: { cacheName: 'fonts', expiration: { maxEntries: 30 } } },
            { urlPattern: /^https:\/\/tile\.openstreetmap\.org\//, handler: 'CacheFirst', options: { cacheName: 'tiles', expiration: { maxEntries: 400, maxAgeSeconds: 7 * 24 * 3600 } } },
            { urlPattern: /^https:\/\/(upload|thumb)\.wikimedia\.org\//, handler: 'CacheFirst', options: { cacheName: 'photos', expiration: { maxEntries: 200, maxAgeSeconds: 30 * 24 * 3600 } } },
          ],
        },
        devOptions: { enabled: false },
      }),
    ],
    server: {
      port: 5173,
      host: true,
      proxy: {
        '/api': { target, changeOrigin: true },
        '/health': { target, changeOrigin: true },
      },
    },
    preview: { port: 4173, host: true, proxy: { '/api': { target, changeOrigin: true }, '/health': { target, changeOrigin: true } } },
    build: { target: 'es2022' },
  };
});
