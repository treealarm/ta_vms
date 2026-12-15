import type { MapVisual } from '../dto/mapDtos'

/**
 * The camera picture every newly placed camera gets unless the administrator chooses another one.
 * It is the same top-down glyph the demo world gives its cameras, with the lens at the north end
 * so the marker's rotation by the heading matches the view cone.
 */
export const DEFAULT_CAMERA_ICON: MapVisual = {
  image: 'PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHdpZHRoPSI2NCIgaGVpZ2h0PSI2NCIgdmlld0JveD0iMCAwIDY0IDY0Ij48cmVjdCB4PSIxOCIgeT0iMjIiIHdpZHRoPSIyOCIgaGVpZ2h0PSIzMCIgcng9IjciIGZpbGw9IiNjZmQ4ZGMiIHN0cm9rZT0iIzBiMGYxNCIgc3Ryb2tlLXdpZHRoPSIzIi8+PHJlY3QgeD0iMjIiIHk9IjgiIHdpZHRoPSIyMCIgaGVpZ2h0PSIxNiIgcng9IjUiIGZpbGw9IiM5MGE0YWUiIHN0cm9rZT0iIzBiMGYxNCIgc3Ryb2tlLXdpZHRoPSIzIi8+PGNpcmNsZSBjeD0iMzIiIGN5PSIxNiIgcj0iNiIgZmlsbD0iIzBkMTUxZCIgc3Ryb2tlPSIjZTNmMmZkIiBzdHJva2Utd2lkdGg9IjIiLz48Y2lyY2xlIGN4PSIzMiIgY3k9IjQwIiByPSI0IiBmaWxsPSIjNzg5MDljIiBzdHJva2U9IiMwYjBmMTQiIHN0cm9rZS13aWR0aD0iMiIvPjwvc3ZnPg==',
  imageWidth: 34,
  imageHeight: 34,
}
