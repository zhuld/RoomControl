import { readFileSync } from 'node:fs'

// 界面版本取 web/package.json，API 版本取项目文件；两者不一致会让状态栏显示错误的升级结果。
const packageJson = JSON.parse(readFileSync(new URL('../web/package.json', import.meta.url), 'utf8'))
const projectFile = readFileSync(
  new URL('../backend/RoomControl.Api/RoomControl.Api.csproj', import.meta.url),
  'utf8',
)
const match = projectFile.match(/<Version>([^<]+)<\/Version>/)

if (!match) {
  console.error('RoomControl.Api.csproj 缺少 <Version> 节点。')
  process.exit(1)
}

if (match[1] !== packageJson.version) {
  console.error(
    `版本不一致：web/package.json 为 ${packageJson.version}，` +
      `RoomControl.Api.csproj 为 ${match[1]}。升级组件时请同步修改两处。`,
  )
  process.exit(1)
}

console.log(`版本一致：${packageJson.version}`)
