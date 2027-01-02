// OpenAPI 文档解析与中文注释合并：把接口契约整理成 API 接口页可直接渲染的结构。
import { describeStatusLabel } from '../api'
import {
  apiAnnotations,
  apiGroups,
  apiParameterDescriptions,
  apiRequestFieldDescriptions,
  apiResponseFieldTypes,
  type ApiGroupId,
} from './apiAnnotations'

// 页面支持的 HTTP 方法；OpenAPI Path Item 中这些键代表具体操作。
export const openApiMethods = ['get', 'post', 'put', 'patch', 'delete', 'head', 'options'] as const

// HTTP 方法的小写形式，与 OpenAPI 文档中的键名一致。
export type OpenApiMethod = (typeof openApiMethods)[number]

// OpenAPI Schema 的最小子集：覆盖当前接口契约用到的类型、引用与组合结构。
export interface OpenApiSchema {
  // 指向 components.schemas 的引用，例如 #/components/schemas/LoginRequest。
  $ref?: string
  // JSON Schema 类型，可能是单个字符串或带 null 的类型数组。
  type?: string | string[]
  // 类型格式，例如 uuid、date-time、int32。
  format?: string
  // 字段说明；当前自动生成的契约通常为空。
  description?: string
  // 默认值。
  default?: unknown
  // 枚举取值。
  enum?: readonly unknown[]
  // 对象属性定义。
  properties?: Record<string, OpenApiSchema>
  // 必填属性名列表。
  required?: readonly string[]
  // 数组元素定义。
  items?: OpenApiSchema
  // 组合类型之一。
  oneOf?: readonly OpenApiSchema[]
  // 组合类型之一。
  anyOf?: readonly OpenApiSchema[]
  // 组合类型之一。
  allOf?: readonly OpenApiSchema[]
  // OpenAPI 3.0 风格的显式可空标记。
  nullable?: boolean
}

// OpenAPI 参数定义。
export interface OpenApiParameter {
  // 参数名。
  name: string
  // 参数位置：path、query、header、cookie。
  in?: string
  // 是否必填。
  required?: boolean
  // 参数说明。
  description?: string
  // 参数结构。
  schema?: OpenApiSchema
}

// OpenAPI 媒体类型内容。
export interface OpenApiMediaType {
  // 该媒体类型的结构定义。
  schema?: OpenApiSchema
}

// OpenAPI 请求体定义。
export interface OpenApiRequestBody {
  // 是否必填。
  required?: boolean
  // 请求体说明。
  description?: string
  // 各媒体类型的结构，常见键为 application/json。
  content?: Record<string, OpenApiMediaType>
}

// OpenAPI 响应定义。
export interface OpenApiResponse {
  // 响应说明，例如 OK、Service Unavailable。
  description?: string
  // 响应体内容。
  content?: Record<string, OpenApiMediaType>
}

// 单个接口操作定义。
export interface OpenApiOperation {
  // 接口摘要，自动生成的文档中多数为空。
  summary?: string
  // 接口详细说明。
  description?: string
  // 查询、路径等参数列表。
  parameters?: OpenApiParameter[]
  // 请求体定义。
  requestBody?: OpenApiRequestBody
  // 状态码到响应定义的映射。
  responses?: Record<string, OpenApiResponse>
  // OpenAPI 标签。
  tags?: string[]
}

// OpenAPI 路径项：同一路径下可按 HTTP 方法定义多个操作。
export type OpenApiPathItem = Partial<Record<OpenApiMethod, OpenApiOperation>>

// OpenAPI 文档的最小结构；多余字段在解析时忽略。
export interface OpenApiDocument {
  // OpenAPI 规范版本，例如 3.1.1。
  openapi?: string
  // 文档元信息。
  info?: {
    // 文档标题。
    title?: string
    // 文档版本。
    version?: string
    // 文档说明。
    description?: string
  }
  // 全部路径定义。
  paths?: Record<string, OpenApiPathItem>
  // 可复用组件定义。
  components?: {
    // 数据模型定义。
    schemas?: Record<string, OpenApiSchema>
  }
}

// 解析后的接口参数展示项。
export interface ApiParameterView {
  // 参数名。
  name: string
  // 参数位置原始值：path、query、header、cookie。
  location: string
  // 是否必填。
  required: boolean
  // 类型文本，例如 string (uuid)、integer (int32)。
  type: string
  // 参数说明。
  description: string
}

// 数据模型字段展示项。
export interface ApiSchemaFieldView {
  // 字段名。
  name: string
  // 字段类型文本；引用类型显示模型名。
  type: string
  // 是否必填。
  required: boolean
  // 默认值、枚举与字段说明等附加信息。
  notes: string[]
}

// 用于 OpenAPI 未提供成功响应字段 Schema 时展示的人工响应说明。
export interface ApiResponseFieldView {
  // 响应字段名或数组项/文件内容标记。
  name: string
  // 字段类型；人工补充类型可使用与 OpenAPI 相同的可读格式。
  type: string
  // 字段含义及内容说明。
  description: string
}

// 一个请求体或响应体对应的数据模型视图。
export interface ApiSchemaView {
  // 引用的模型名称；内联结构为 null。
  model: string | null
  // 根类型文本。
  type: string
  // 对象字段列表；非对象或无字段时为空数组。
  fields: ApiSchemaFieldView[]
}

// 解析后的请求体视图。
export interface ApiRequestBodyView extends ApiSchemaView {
  // 请求体是否必填。
  required: boolean
  // 选用的媒体类型，例如 application/json。
  contentType: string
}

// 解析后的响应视图。
export interface ApiResponseView {
  // 状态码文本，例如 200、204、default。
  status: string
  // 状态码中文标签，例如 成功、已创建。
  statusText: string
  // OpenAPI 中的原始响应说明。
  description: string
  // 响应体模型；无响应体时为 null。
  schema: ApiSchemaView | null
}

// 解析并合并中文注释后的单个接口。
export interface ApiOperationView {
  // 唯一键：大写方法 + 空格 + 路径。
  key: string
  // 大写 HTTP 方法。
  method: string
  // 接口路径。
  path: string
  // 所属分组。
  group: ApiGroupId
  // 接口标题，优先使用中文注释。
  summary: string
  // 接口说明，优先使用中文注释。
  description: string
  // 访问权限说明。
  permission: string
  // 是否已匹配到中文注释。
  annotated: boolean
  // OpenAPI 文档中的原始摘要。
  specSummary: string
  // OpenAPI 文档中的原始说明。
  specDescription: string
  // 请求参数列表。
  parameters: ApiParameterView[]
  // 请求体视图；无请求体时为 null。
  requestBody: ApiRequestBodyView | null
  // 响应列表，按状态码升序排列。
  responses: ApiResponseView[]
  // 人工补充的响应字段说明；仅在响应 Schema 缺少可展开字段时作为详情表格显示。
  responseFields: ApiResponseFieldView[]
}

// 从 $ref 中取出模型名；非组件引用或格式异常时返回 null。
function refNameFrom(ref: string | undefined): string | null {
  if (!ref) return null
  const prefix = '#/components/schemas/'
  if (!ref.startsWith(prefix)) return null
  const name = ref.slice(prefix.length)
  return name ? decodeURIComponent(name).replace(/~1/g, '/').replace(/~0/g, '~') : null
}

// 判断路径项中的键是否为受支持的 HTTP 方法。
function isOpenApiMethod(value: string): value is OpenApiMethod {
  return (openApiMethods as readonly string[]).includes(value)
}

// 判断是否为内部接口路径：内部接口只在服务间调用，不在对外 API 接口页展示。
export function isInternalApiPath(path: string): boolean {
  const normalized = path.toLowerCase()
  return (
    normalized === '/internal' ||
    normalized.startsWith('/internal/') ||
    normalized.startsWith('/api/internal/')
  )
}

// 返回删除内部接口路径后的文档副本，用于保存仅含对外接口的 OpenAPI 文件。
export function withoutInternalPaths(document: OpenApiDocument): OpenApiDocument {
  const paths = Object.fromEntries(
    Object.entries(document.paths ?? {}).filter(([path]) => !isInternalApiPath(path)),
  )
  return { ...document, paths }
}

// 沿 $ref 链解析模型，同时返回最外层引用名；循环引用时停止继续展开。
function resolveSchema(
  document: OpenApiDocument,
  schema: OpenApiSchema | undefined,
): { schema: OpenApiSchema | undefined; name: string | null } {
  let current = schema
  let name: string | null = null
  const visited = new Set<string>()
  while (current?.$ref) {
    const refName = refNameFrom(current.$ref)
    if (!refName || visited.has(refName)) break
    visited.add(refName)
    const target = document.components?.schemas?.[refName]
    if (!target) break
    name = refName
    current = target
  }
  return { schema: current, name }
}

// 将 OpenAPI 结构格式化为可读类型文本，例如 string (uuid)、ConfigTarget[]、Once | Weekly。
export function formatSchemaType(
  document: OpenApiDocument,
  schema: OpenApiSchema | undefined,
  depth = 0,
): string {
  if (!schema) return '任意值'
  const refName = refNameFrom(schema.$ref)
  if (refName) return refName
  if (depth > 4) return '…'

  const union = schema.oneOf ?? schema.anyOf
  if (union?.length) {
    return union.map((item) => formatSchemaType(document, item, depth + 1)).join(' | ')
  }
  if (schema.allOf?.length) {
    return schema.allOf.map((item) => formatSchemaType(document, item, depth + 1)).join(' & ')
  }
  if (schema.enum?.length) {
    return schema.enum.map((value) => (value === null ? 'null' : String(value))).join(' | ')
  }

  const rawTypes = Array.isArray(schema.type) ? [...schema.type] : schema.type ? [schema.type] : []
  const nullable = schema.nullable === true || rawTypes.includes('null')
  let types = rawTypes.filter((type) => type !== 'null')
  if (types.length === 0) {
    if (schema.properties) types = ['object']
    else if (schema.items) types = ['array']
    else return nullable ? 'null' : '任意值'
  }

  const labels = types.map((type) => {
    if (type === 'array') {
      return `${schema.items ? formatSchemaType(document, schema.items, depth + 1) : '任意值'}[]`
    }
    if (type === 'object') return 'object'
    return schema.format ? `${type} (${schema.format})` : type
  })
  const text = labels.join(' | ')
  return nullable ? `${text} | null` : text
}

// 将布尔、数字、字符串等默认值格式化为简短文本。
function formatDefaultValue(value: unknown): string {
  if (typeof value === 'string') return JSON.stringify(value)
  if (value === null) return 'null'
  if (typeof value === 'object') return JSON.stringify(value)
  return String(value)
}

// 从媒体类型映射中选出用于展示的结构：优先 JSON，其次第一个媒体类型。
function pickContentSchema(
  content: Record<string, OpenApiMediaType> | undefined,
): { contentType: string; schema: OpenApiSchema } | null {
  if (!content) return null
  const entries = Object.entries(content).filter(([, media]) => Boolean(media?.schema))
  if (entries.length === 0) return null
  const selected =
    entries.find(([contentType]) => contentType.toLowerCase().includes('json')) ?? entries[0]
  return { contentType: selected[0], schema: selected[1].schema! }
}

// 构造请求体/响应的模型视图：解析根引用并展开对象或数组元素的第一层字段。
function buildSchemaView(
  document: OpenApiDocument,
  schema: OpenApiSchema,
  fieldDescriptions?: Record<string, string>,
): ApiSchemaView {
  const resolved = resolveSchema(document, schema)
  const target = resolved.schema?.type === 'array' && resolved.schema.items
    ? resolveSchema(document, resolved.schema.items).schema
    : resolved.schema
  const required = new Set(target?.required ?? [])
  const fields: ApiSchemaFieldView[] = []

  for (const [name, property] of Object.entries(target?.properties ?? {})) {
    const notes: string[] = []
    const description = property.description?.trim() || fieldDescriptions?.[name]
    if (description) notes.push(description)
    if (property.default !== undefined) notes.push(`默认 ${formatDefaultValue(property.default)}`)
    if (property.enum?.length) {
      const values = property.enum
        .filter((value) => value !== null)
        .map((value) => String(value))
      if (values.length > 0) notes.push(`可选值：${values.join(' / ')}`)
    }
    fields.push({
      name,
      type: formatSchemaType(document, property),
      required: required.has(name),
      notes,
    })
  }

  return {
    model: resolved.name,
    type: formatSchemaType(document, schema),
    fields,
  }
}

// 把 OpenAPI 参数转为页面展示项；路径参数默认视为必填。
function parseParameter(document: OpenApiDocument, parameter: OpenApiParameter): ApiParameterView {
  const location = parameter.in ?? 'query'
  return {
    name: parameter.name,
    location,
    required: parameter.required === true || parameter.in === 'path',
    type: formatSchemaType(document, parameter.schema),
    description:
      parameter.description?.trim() ||
      apiParameterDescriptions[`${location}:${parameter.name}`] ||
      '尚未补充中文说明。',
  }
}

// 将状态码转换为中文标签：数字状态码沿用全局状态说明，其余保留通用文案。
function responseStatusText(status: string): string {
  if (/^\d{3}$/.test(status)) return describeStatusLabel(Number(status))
  return status === 'default' ? '默认响应' : '响应'
}

// 将响应映射转为有序列表，数字状态码在前且按升序排列。
function parseResponses(
  document: OpenApiDocument,
  responses: Record<string, OpenApiResponse> | undefined,
  responseFields?: Record<string, string>,
): ApiResponseView[] {
  const entries = Object.entries(responses ?? {})
  entries.sort(([left], [right]) => {
    const leftRank = /^\d{3}$/.test(left) ? Number(left) : 1000
    const rightRank = /^\d{3}$/.test(right) ? Number(right) : 1000
    return leftRank - rightRank || left.localeCompare(right)
  })
  return entries.map(([status, response]) => {
    const content = pickContentSchema(response?.content)
    return {
      status,
      statusText: responseStatusText(status),
      description: response?.description?.trim() ?? '',
      schema: content
        ? buildSchemaView(
          document,
          content.schema,
          status.startsWith('2') ? responseFields : undefined,
        )
        : null,
    }
  })
}

// 解析整个 OpenAPI 文档：枚举全部路径与方法，并合并中文注释与模型信息。
export function parseOpenApiOperations(document: OpenApiDocument): ApiOperationView[] {
  const operations: ApiOperationView[] = []
  for (const [path, pathItem] of Object.entries(document.paths ?? {})) {
    if (!pathItem || typeof pathItem !== 'object') continue
    // 内部接口不属于对外契约，即使出现在 OpenAPI 文档中也不展示。
    if (isInternalApiPath(path)) continue
    for (const [methodKey, operation] of Object.entries(pathItem)) {
      if (!isOpenApiMethod(methodKey) || !operation) continue
      const method = methodKey.toUpperCase()
      const key = `${method} ${path}`
      const annotation = apiAnnotations[key]
      const specSummary = operation.summary?.trim() ?? ''
      const specDescription = operation.description?.trim() ?? ''
      const content = pickContentSchema(operation.requestBody?.content)
      const requestBody: ApiRequestBodyView | null =
        operation.requestBody && content
          ? {
            ...buildSchemaView(document, content.schema, {
              ...apiRequestFieldDescriptions,
              ...annotation?.requestFields,
            }),
            required: operation.requestBody.required === true,
            contentType: content.contentType,
          }
          : null
      operations.push({
        key,
        method,
        path,
        group: annotation?.group ?? 'other',
        summary: annotation?.summary ?? (specSummary || '未命名接口'),
        description:
          annotation?.description ??
          (specDescription || specSummary || '该接口尚未补充中文说明，请参考原始 OpenAPI 文档。'),
        permission: annotation?.permission ?? '未标注',
        annotated: Boolean(annotation),
        specSummary,
        specDescription,
        parameters: (operation.parameters ?? []).map((parameter) =>
          parseParameter(document, parameter),
        ),
        requestBody,
        responses: parseResponses(document, operation.responses, annotation?.responseFields),
        responseFields: Object.entries(annotation?.responseFields ?? {}).map(
          ([name, description]) => {
            const leafName = name === '[]' || name === '文件内容'
              ? name
              : name.split('.').pop()?.replace(/\[\]/g, '') ?? name
            return {
              name,
              type:
                annotation?.responseFieldTypes?.[name] ??
                apiResponseFieldTypes[leafName] ??
                '尚未标注类型',
              description,
            }
          },
        ),
      })
    }
  }

  // 按分组定义顺序稳定排序，组内保留 OpenAPI 文档中的路径顺序。
  const groupOrder = new Map<ApiGroupId, number>(
    apiGroups.map((group, index) => [group.id, index]),
  )
  operations.sort(
    (left, right) =>
      (groupOrder.get(left.group) ?? Number.MAX_SAFE_INTEGER) -
      (groupOrder.get(right.group) ?? Number.MAX_SAFE_INTEGER),
  )
  return operations
}

// 获取分组元信息；供页面按分组聚合时复用。
export function findApiGroup(groupId: ApiGroupId) {
  return apiGroups.find((group) => group.id === groupId) ?? apiGroups[apiGroups.length - 1]
}
