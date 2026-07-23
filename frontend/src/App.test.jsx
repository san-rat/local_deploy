import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import App from './App'

const task = {
  id: 1,
  title: 'Test task',
  description: 'A task from the mocked API',
  status: 'Pending',
  priority: 'Medium',
  createdAt: '2026-07-23T08:30:00Z',
  updatedAt: '2026-07-23T08:30:00Z',
}

function jsonResponse(body, status = 200) {
  return {
    ok: status >= 200 && status < 300,
    status,
    json: async () => body,
  }
}

function mockDashboard({ tasks = [task], activityFails = false } = {}) {
  const fetchMock = vi.fn(async (url, options = {}) => {
    const path = String(url)

    if (path.includes('/health')) {
      return jsonResponse({ status: 'running', database: 'connected', redis: 'connected' })
    }

    if (path.includes('/api/tasks/summary')) {
      return jsonResponse({ total: tasks.length, pending: 1, inProgress: 0, completed: 0, blocked: 0 })
    }

    if (path.includes('/api/activity')) {
      if (activityFails) {
        throw new Error('Activity unavailable')
      }

      return jsonResponse([])
    }

    if (path.includes('/api/tasks')) {
      return jsonResponse(options.method === 'PUT' ? { ...tasks[0], status: 'Pending' } : tasks)
    }

    throw new Error(`Unexpected fetch URL: ${path}`)
  })

  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
})

describe('App', () => {
  it('renders fetched task titles', async () => {
    mockDashboard()

    render(<App />)

    expect(await screen.findByText('Test task')).toBeInTheDocument()
  })

  it('blocks create submission with an empty title', async () => {
    const fetchMock = mockDashboard()

    render(<App />)
    await screen.findByText('Test task')
    fireEvent.click(screen.getByRole('button', { name: 'Create Task' }))

    expect(screen.getByText('Task title is required.')).toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([url, options]) => (
      url === '/api/tasks' && options?.method === 'POST'
    ))).toBe(false)
  })

  it('cycles Blocked status back to Pending', async () => {
    const blockedTask = { ...task, status: 'Blocked' }
    const fetchMock = mockDashboard({ tasks: [blockedTask] })

    render(<App />)
    fireEvent.click(await screen.findByRole('button', { name: 'Next Status' }))

    await waitFor(() => {
      const putCall = fetchMock.mock.calls.find(([url, options]) => (
        url === '/api/tasks/1' && options?.method === 'PUT'
      ))

      expect(putCall).toBeDefined()
      expect(putCall[1].body).toBe(JSON.stringify({ status: 'Pending' }))
    })
  })

  it('shows an activity partial-error notice while task data renders', async () => {
    mockDashboard({ activityFails: true })

    render(<App />)

    expect(await screen.findByText('Test task')).toBeInTheDocument()
    expect(screen.getByText('Could not load recent activity. Task data is still available.')).toBeInTheDocument()
  })
})
