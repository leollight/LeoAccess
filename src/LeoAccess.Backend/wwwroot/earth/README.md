# Earth assets and attribution

These assets are served locally by the LEO ACCESS website. No API key, CDN token or
paid imagery service is used.

| File | Source | Licence / credit |
| --- | --- | --- |
| `hd/day.webp`, `sd/day.webp` | NASA Visible Earth — Blue Marble Next Generation (true colour) | NASA imagery; credit NASA Earth Observatory |
| `hd/night.webp`, `sd/night.webp` | NASA Scientific Visualization Studio — Black Marble 2016 (SVS 30876) | NASA imagery; credit NASA Goddard / NASA SVS |
| `hd/clouds.webp`, `sd/clouds.webp` | NASA cloud composite (fair-weather clouds), via the open `turban/webgl-earth` texture set | NASA imagery |
| `hd/elevation.webp`, `sd/elevation.webp` | NASA Blue Marble topography / bathymetry, via the open `turban/webgl-earth` texture set | NASA imagery |
| `hd/roughness.webp`, `sd/roughness.webp` | Derived locally from the water mask for ocean specular response | Derived from NASA data |
| `earth-poster.webp`, `earth-poster-sm.webp` | Rendered locally from the day/night textures for loading and fallback states | Derived from NASA data |
| Country boundaries (`/data/ne_110m_admin_0_countries.json`) | Natural Earth 1:110m Admin 0 Countries | Public domain - naturalearthdata.com |

Transformations applied for the web: equirectangular textures were resized to
4K/2K (day) and 2K/1K (night, clouds, elevation, roughness), converted to WebP,
and the water mask was converted into a roughness map. The static globe poster is
an orthographic render generated locally from the same textures.

Source links:

- NASA Blue Marble: <https://visibleearth.nasa.gov/collection/1484/blue-marble>
- NASA Black Marble 2016: <https://svs.gsfc.nasa.gov/30876/>
- Natural Earth: <https://www.naturalearthdata.com/>
- Open Earth texture set used for conversion reference: <https://github.com/turban/webgl-earth>

The LEO ACCESS lion emblem and wordmark are the approved brand assets. The 3D
versions under `/brand/3d/` are vector traces made from those approved PNG assets;
they are not redesigned or substituted.
