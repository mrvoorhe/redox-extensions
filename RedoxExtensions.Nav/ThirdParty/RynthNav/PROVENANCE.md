# RynthNav provenance

Vendored verbatim from RynthSuite (MIT, see LICENSE-RynthSuite.txt).  Never edit these files in place: put a patch in
`patches/` and list it below, or copy the needed function into `RedoxExtensions.Nav/Compat/`.  Update with
`python3 meta-tools/sync_rynthnav.py [--commit <sha>] [--apply]` (it reads the table below).

- Upstream: mrvoorhe/RynthSuite (fork of tombohar/RynthSuite)
- Upstream commit: `1e7c9924c816d8b2c29f27eda95b8ab7e5239870`

| Upstream path | Vendored path | SHA-256 | Patches |
|---|---|---|---|
| `Plugins/RynthCore.Plugin.RynthNav/NavCoords.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/NavCoords.cs` | `0227080233a0f2044d4ceb45f46950f1913c1a5fca8eb6f00b46fd71e0058e39` | none |
| `Plugins/RynthCore.Plugin.RynthNav/Atlas.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/Atlas.cs` | `a37e5618920d045197ff8e207ef19020c50594e0760beca18bb7a3d038a4b584` | none |
| `Plugins/RynthCore.Plugin.RynthNav/Entrance.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/Entrance.cs` | `bc248c48b89b5a406bf49825a6c1a227c01e5d11139f1e810cfb4c239dd57763` | none |
| `Plugins/RynthCore.Plugin.RynthNav/RecallMemory.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/RecallMemory.cs` | `d8f4da2d74867bc33d934dc2b5ec68e9feb12d01465b3268da341a4e0c265d11` | none |
| `Plugins/RynthCore.Plugin.RynthNav/RecallPlanner.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/RecallPlanner.cs` | `b69b228862500a87267479bd5017db914a189c4a29c394fc67b529ae987b24af` | none |
| `Plugins/RynthCore.Plugin.RynthNav/TownNet.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/TownNet.cs` | `a8720fcc77a8bf6908e968b628e334b06329f205d6ffc4f5e4e3f7f6f026a066` | none |
| `Plugins/RynthCore.Plugin.RynthNav/TravelPlan.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/TravelPlan.cs` | `620d6cff5c019daff0d4fd4bfecda7015d25860ff18aac370bf2552140bb53b3` | none |
| `Plugins/RynthCore.Plugin.RynthNav/PortalAvoid.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/PortalAvoid.cs` | `01e4a234e93e50a88066d46411b51a0cf843661a398ead8bb7227c4d2cec2761` | none |
| `Plugins/RynthCore.Plugin.RynthNav/AvoidFilter.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/AvoidFilter.cs` | `4765c6cd0b2e754f923a62b338e3af17eba523337cf86e4dff20b360c0967bb8` | none |
| `Plugins/RynthCore.Plugin.RynthNav/AreaFilter.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/AreaFilter.cs` | `9da0659414f125df29c0b27517be0e00120498f226023e74ef1f681bac8de332` | none |
| `Plugins/RynthCore.Plugin.RynthNav/BuildingOutlines.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/BuildingOutlines.cs` | `b655d4522690c92d40e59003d3674716f498ace57871a603ea63c70ddf6b75d4` | none |
| `Plugins/RynthCore.Plugin.RynthNav/NavRegions.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/NavRegions.cs` | `89c43c85db19106be7bc5988a298b4ad9f444484e3b6cd816a502386b798a75f` | none |
| `Plugins/RynthCore.Plugin.RynthNav/NavGraph.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/NavGraph.cs` | `bca5b217684b0b2790e1f0166a17cbf32e506189402f69f9344ef6222e9bb457` | none |
| `Plugins/RynthCore.Plugin.RynthNav/NavCoarse.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/NavCoarse.cs` | `be7d9c028a91955827498f1685e13b0cabd900a314279d72721c428ae93ac6fe` | none |
| `Plugins/RynthCore.Plugin.RynthNav/DungeonTileFile.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/DungeonTileFile.cs` | `30d12573decf95b94e235894a86ed185b35b77c76b5c458c1259a8e5858b0713` | none |
| `Plugins/RynthCore.Plugin.RynthNav/TilePathFinder.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/TilePathFinder.cs` | `c5584039f2a5d504666b212eca6760379fc2e05eb180b48561c5546452968ef9` | none |
| `Plugins/RynthCore.Plugin.RynthNav/TripPlan.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/TripPlan.cs` | `843d25ecd30aede5b024231b56dfce2d3e8a396ba0a02a70c4e54b0df001851d` | none |
| `Plugins/RynthCore.Plugin.RynthNav/TripPath.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/TripPath.cs` | `425e607e3d1b7f61d86e895bd2cd8fb516f80bee2188ad8556aaafe2d5ec7ad6` | none |
| `Plugins/RynthCore.Plugin.RynthNav/NavPathQuery.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/NavPathQuery.cs` | `daf979394de2217b3d9785fc9a50b3befe0aa9fb95f312fec1bca92ac46ccf85` | none |
| `Plugins/RynthCore.Plugin.RynthNav/WalkSteer.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/WalkSteer.cs` | `1526e0c8288a8e3da57c5cf5d9c82845e3b4a94717016047427a2764d9c31365` | none |
| `Plugins/Shared/RynthNavPathApi.cs` | `ThirdParty/RynthNav/Plugins/Shared/RynthNavPathApi.cs` | `c7f872607789f6aacbdb028d3a2598da63f0b5fbbb54f6901882a69259dd9d4b` | none |
| `Tools/RynthNav.PortalGraph/PortalRoute.cs` | `ThirdParty/RynthNav/Tools/RynthNav.PortalGraph/PortalRoute.cs` | `a6ac77bc445f1fa23605a6e305d596fbd3e245e33c06a0987747c564ca57a872` | none |
| `Shared/RynthCore.TerrainData/DatDatabase.cs` | `ThirdParty/RynthNav/Shared/RynthCore.TerrainData/DatDatabase.cs` | `7555feb5a21d8881935dae90c6cde82938607bc49f56682f385fffdf5470ef7d` | none |
| `Shared/RynthCore.TerrainData/LruCache.cs` | `ThirdParty/RynthNav/Shared/RynthCore.TerrainData/LruCache.cs` | `b9e5b981a1dcd9aaad0690812d93dc15cf070685729db7c84f21f88cf555fde0` | none |
| `Tools/RynthNav.TownNet/CellDat.cs` | `ThirdParty/RynthNav/Tools/RynthNav.TownNet/CellDat.cs` | `01f9e6dd7d3e26b6c31ce8aa14d703c70b2fdefeab4187c830a6deda1de30ebc` | none |
| `Tools/RynthNav.TownNet/Models.cs` | `ThirdParty/RynthNav/Tools/RynthNav.TownNet/Models.cs` | `f002be9f649e9026cb9b850c884e8abcc3d88266884c07d988123ced187c90ac` | none |
| `Tools/RynthNav.TownNet/Geometry.cs` | `ThirdParty/RynthNav/Tools/RynthNav.TownNet/Geometry.cs` | `0663faf25943afb16867fc6c461d2b1137ef20d8e4dfef75ecaaaa17a4db9877` | none |
