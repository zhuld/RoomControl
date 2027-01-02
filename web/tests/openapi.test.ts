import { describe, expect, it } from 'vitest'
import openApiDocument from '../../docs/openapi/RoomControl.Api.json'
import { apiAnnotations } from '../src/lib/apiAnnotations'
import {
  formatSchemaType,
  parseOpenApiOperations,
  withoutInternalPaths,
  type OpenApiDocument,
} from '../src/lib/openapi'

// 读取仓库中的 OpenAPI 契约，确保解析器与中文注释覆盖后端全部接口。
const document = openApiDocument as unknown as OpenApiDocument

describe('OpenAPI 接口解析', () => {
  it('parses every operation in the OpenAPI document', () => {
    const operations = parseOpenApiOperations(document)
    const specKeys = new Set<string>()
    for (const [path, pathItem] of Object.entries(document.paths ?? {})) {
      for (const method of Object.keys(pathItem)) {
        if (['get', 'post', 'put', 'patch', 'delete', 'head', 'options'].includes(method)) {
          specKeys.add(`${method.toUpperCase()} ${path}`)
        }
      }
    }

    expect(operations).toHaveLength(specKeys.size)
    expect(new Set(operations.map((operation) => operation.key))).toEqual(specKeys)
    expect(operations.every((operation) => operation.annotated)).toBe(true)
  })

  it('contains Chinese annotations for every OpenAPI operation', () => {
    const specKeys = new Set<string>()
    for (const [path, pathItem] of Object.entries(document.paths ?? {})) {
      for (const method of Object.keys(pathItem)) {
        if (['get', 'post', 'put', 'patch', 'delete', 'head', 'options'].includes(method)) {
          specKeys.add(`${method.toUpperCase()} ${path}`)
        }
      }
    }

    expect(new Set(Object.keys(apiAnnotations))).toEqual(specKeys)
  })

  it('documents every parameter in the OpenAPI contract', () => {
    const undocumented = parseOpenApiOperations(document).flatMap((operation) =>
      operation.parameters
        .filter((parameter) => parameter.description === '尚未补充中文说明。')
        .map((parameter) => `${operation.key}: ${parameter.location} ${parameter.name}`),
    )

    expect(undocumented).toEqual([])
  })

  it('shows descriptions for request fields on POST and PUT operations', () => {
    const undocumented = parseOpenApiOperations(document)
      .filter((operation) => operation.method === 'POST' || operation.method === 'PUT')
      .flatMap((operation) =>
        (operation.requestBody?.fields ?? [])
          .filter((field) => field.notes.length === 0)
          .map((field) => `${operation.key}: ${field.name}`),
      )

    expect(undocumented).toEqual([])

    const login = parseOpenApiOperations(document)
      .find((operation) => operation.key === 'POST /api/auth/login')
    expect(login?.requestBody?.fields.find((field) => field.name === 'password')?.notes[0])
      .toContain('密码')
  })

  it('documents concrete response fields for every GET operation', () => {
    const operations = parseOpenApiOperations(document)
    const undocumented = operations
      .filter((operation) => operation.method === 'GET')
      .filter((operation) => {
        const successfulResponse = operation.responses.find((response) =>
          response.status.startsWith('2'),
        )
        if (!successfulResponse) return true

        const schemaFields = successfulResponse.schema?.fields ?? []
        return schemaFields.length
          ? schemaFields.some((field) => field.notes.length === 0)
          : operation.responseFields.length === 0
      })
      .map((operation) => operation.key)

    expect(undocumented).toEqual([])

    const missingTypes = operations
      .filter((operation) => operation.method === 'GET')
      .flatMap((operation) =>
        operation.responseFields
          .filter((field) => !field.type || field.type === '尚未标注类型')
          .map((field) => `${operation.key}: ${field.name}`),
      )
    expect(missingTypes).toEqual([])

    const rooms = operations.find((operation) => operation.key === 'GET /api/rooms')
    expect(rooms?.responseFields.find((field) => field.name === '[].stateEpoch')?.description)
      .toContain('服务端状态纪元')
    expect(rooms?.responseFields.find((field) => field.name === '[].version')?.type)
      .toBe('integer')
  })

  it('groups operations in the configured order and keeps detail fields', () => {
    const operations = parseOpenApiOperations(document)
    const groupOrder = operations.map((operation) => operation.group)
    const firstCamera = groupOrder.indexOf('camera')
    const firstAutomation = groupOrder.indexOf('automation')
    expect(firstCamera).toBeGreaterThan(-1)
    expect(firstAutomation).toBeGreaterThan(firstCamera)

    const createUser = operations.find((operation) => operation.key === 'POST /api/users')
    expect(createUser?.summary).toBe('创建账号')
    expect(createUser?.permission).toBe('admin')
    expect(createUser?.requestBody?.model).toBe('CreateUserRequest')
    expect(createUser?.requestBody?.fields.map((field) => field.name)).toEqual([
      'username',
      'password',
      'role',
      'isActive',
    ])
    expect(createUser?.requestBody?.fields.every((field) => field.required)).toBe(true)

    const logs = operations.find((operation) => operation.key === 'GET /api/logs')
    expect(logs?.parameters.map((parameter) => parameter.name)).toContain('limit')
    expect(logs?.responses[0]?.schema?.model).toBe('AuditLogPageResponse')
    expect(logs?.responses[0]?.schema?.fields.find((field) => field.name === 'items')?.notes[0])
      .toContain('occurredAtUtc')

    const recordings = operations.find((operation) => operation.key === 'GET /api/camera/recordings')
    expect(recordings?.responses[0]?.schema?.fields.map((field) => field.name)).toEqual([
      'roomId',
      'roomName',
      'building',
      'floor',
      'canDelete',
      'recording',
    ])
    expect(recordings?.responses[0]?.schema?.fields.every((field) => field.notes.length > 0)).toBe(true)
  })

  it('formats nullable, enum, array and union schema types', () => {
    expect(formatSchemaType(document, { type: ['null', 'string'] })).toBe('string | null')
    expect(
      formatSchemaType(document, {
        enum: ['Once', 'Weekly'],
      }),
    ).toBe('Once | Weekly')
    expect(
      formatSchemaType(document, {
        type: ['null', 'array'],
        items: { $ref: '#/components/schemas/ConfigTarget' },
      }),
    ).toBe('ConfigTarget[] | null')
    expect(
      formatSchemaType(document, {
        oneOf: [{ type: 'null' }, { $ref: '#/components/schemas/ConfigController' }],
      }),
    ).toBe('null | ConfigController')
  })

  it('excludes internal endpoints from the external API interface page', () => {
    const extended: OpenApiDocument = {
      paths: {
        '/internal/media/v1/rooms': {
          post: { responses: { 200: { description: 'OK' } } },
        },
        '/api/internal/debug': {
          get: { responses: { 200: { description: 'OK' } } },
        },
        '/api/rooms': {
          get: { responses: { 200: { description: 'OK' } } },
        },
      },
    }
    const operations = parseOpenApiOperations(extended)
    expect(operations.map((operation) => operation.key)).toEqual(['GET /api/rooms'])

    const saved = withoutInternalPaths(extended)
    expect(Object.keys(saved.paths ?? {})).toEqual(['/api/rooms'])
  })

  it('keeps unannotated operations visible for future OpenAPI additions', () => {
    const extended: OpenApiDocument = {
      paths: {
        '/api/future': {
          get: {
            summary: '未来接口',
            responses: { 200: { description: 'OK' } },
          },
        },
      },
    }
    const operations = parseOpenApiOperations(extended)
    expect(operations).toHaveLength(1)
    expect(operations[0]).toMatchObject({
      key: 'GET /api/future',
      group: 'other',
      annotated: false,
      summary: '未来接口',
      permission: '未标注',
    })
  })
})
