import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import vue from '@vitejs/plugin-vue'
import { defineConfig, loadEnv } from 'vite'

// 前端版本只维护在 package.json，构建时注入页面，避免界面里再写死一份。
const { version } = JSON.parse(readFileSync(new URL('./package.json', import.meta.url), 'utf8')) as { version: string }

export default defineConfig(({ mode, command }) => {
  // envDirectory 常量：保存env Directory的当前状态或计算值。
  const envDirectory = fileURLToPath(new URL('..', import.meta.url))
  // apiProxyTarget 常量：保存api Proxy Target的当前状态或计算值。
  const apiProxyTarget = loadEnv(mode, envDirectory, 'VITE_').VITE_API_PROXY_TARGET?.trim()

  if (command === 'serve' && !apiProxyTarget) {
    throw new Error('缺少 VITE_API_PROXY_TARGET，请在仓库根目录 .env 中配置 API 地址。')
  }

  if (apiProxyTarget) {
    // proxyUrl 变量：保存proxy Url的当前状态或计算值。
    let proxyUrl: URL
    try {
      proxyUrl = new URL(apiProxyTarget)
    } catch {
      throw new Error('VITE_API_PROXY_TARGET 必须是有效的 HTTP 或 HTTPS 地址。')
    }

    if (proxyUrl.protocol !== 'http:' && proxyUrl.protocol !== 'https:') {
      throw new Error('VITE_API_PROXY_TARGET 必须是有效的 HTTP 或 HTTPS 地址。')
    }
  }

  return {
    plugins: [vue()],
    define: {
      __APP_VERSION__: JSON.stringify(version),
    },
    build: {
      // 交互原语与日期库体积较大且很少变化，拆成独立分包便于浏览器长期缓存。
      rolldownOptions: {
        output: {
          codeSplitting: {
            groups: [
              { name: 'vendor-vue', test: /node_modules[\\/](?:vue|@vue)[\\/]/ },
              { name: 'vendor-signalr', test: /node_modules[\\/]@microsoft[\\/]signalr[\\/]/ },
            ],
          },
        },
      },
    },
    server: {
      // 默认只绑定回环地址；npm run dev:host 会覆盖为所有网卡，供其他电脑访问调试页面。
      host: '127.0.0.1',
      proxy: apiProxyTarget
        ? {
            // xfwd 让后端拿到真实客户端 IP，与生产反向代理行为一致。
            '/api': { target: apiProxyTarget, xfwd: true },
            '/health': { target: apiProxyTarget, xfwd: true },
            '/hubs': {
              target: apiProxyTarget,
              ws: true,
              xfwd: true,
            },
          }
        : undefined,
    },
  }
})
