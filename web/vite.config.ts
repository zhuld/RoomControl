import { readFileSync } from 'node:fs'
import vue from '@vitejs/plugin-vue'
import { defineConfig } from 'vite'

// 前端版本只维护在 package.json，构建时注入页面，避免界面里再写死一份。
const { version } = JSON.parse(readFileSync(new URL('./package.json', import.meta.url), 'utf8')) as { version: string }

export default defineConfig({
  plugins: [vue()],
  define: {
    __APP_VERSION__: JSON.stringify(version),
  },
  build: {
    // 交互原语与日期库体积较大且很少变化，拆成独立分包便于浏览器长期缓存。
    rollupOptions: {
      output: {
        manualChunks: {
          'vendor-vue': ['vue'],
          'vendor-signalr': ['@microsoft/signalr'],
        },
      },
    },
  },
  server: {
    // 默认只绑定回环地址；npm run dev:host 会覆盖为所有网卡，供其他电脑访问调试页面。
    host: '127.0.0.1',
    proxy: {
      // xfwd 让后端拿到真实客户端 IP，与生产反向代理行为一致。
      '/api': { target: 'http://localhost:5000', xfwd: true },
      '/health': { target: 'http://localhost:5000', xfwd: true },
      '/hubs': {
        target: 'http://localhost:5000',
        ws: true,
        xfwd: true,
      },
    },
  },
})
