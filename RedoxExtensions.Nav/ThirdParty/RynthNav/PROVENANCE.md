# RynthNav provenance

Vendored verbatim from RynthSuite (MIT, see LICENSE-RynthSuite.txt).  Never edit these files in place: put a patch in
`patches/` and list it below, or copy the needed function into `RedoxExtensions.Nav/Compat/`.  Update with
`python3 meta-tools/sync_rynthnav.py [--commit <sha>] [--apply]` (it reads the table below).

- Upstream: mrvoorhe/RynthSuite (fork of tombohar/RynthSuite)
- Upstream commit: `960cd8eab974cbb4c50c0b555ed938a9cecdabbe`

| Upstream path | Vendored path | SHA-256 | Patches |
|---|---|---|---|
| `Plugins/RynthCore.Plugin.RynthNav/NavCoords.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/NavCoords.cs` | `0227080233a0f2044d4ceb45f46950f1913c1a5fca8eb6f00b46fd71e0058e39` | none |
| `Plugins/RynthCore.Plugin.RynthNav/Atlas.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/Atlas.cs` | `0de42e106e29b6c326e206c60f8e298b1b755ce40d08c6414f050b041bc28e6c` | none |
| `Plugins/RynthCore.Plugin.RynthNav/Entrance.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/Entrance.cs` | `032a3cf5e95b7e9f16bbcce264b9578771a0cd27bb6cbe4fbb564e94426fe133` | none |
| `Plugins/RynthCore.Plugin.RynthNav/RecallMemory.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/RecallMemory.cs` | `e44a25c3dbb8cd7a7c6bc871e28f06340e4325f578ea632cdf0cc3134e148c36` | none |
| `Plugins/RynthCore.Plugin.RynthNav/RecallPlanner.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/RecallPlanner.cs` | `62457e940c523e4eca7df34dad842011dc1a56c6204a88c20c1740bdbdd5d4d4` | none |
| `Plugins/RynthCore.Plugin.RynthNav/TownNet.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/TownNet.cs` | `93f2f5b647fbecc3c69cfa85e785435dd120d708163d500ca39084098aa17ffe` | none |
| `Plugins/RynthCore.Plugin.RynthNav/TravelPlan.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/TravelPlan.cs` | `422125c0917bf1807446fb9e70cb465112cf666a9aa38f045742d68e7277cc70` | none |
| `Plugins/RynthCore.Plugin.RynthNav/PortalAvoid.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/PortalAvoid.cs` | `174df76041219e04b840f76df63edd0d189f0ef5b78c0a91adccce35c7180688` | none |
| `Plugins/RynthCore.Plugin.RynthNav/AvoidFilter.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/AvoidFilter.cs` | `4765c6cd0b2e754f923a62b338e3af17eba523337cf86e4dff20b360c0967bb8` | none |
| `Plugins/RynthCore.Plugin.RynthNav/AreaFilter.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/AreaFilter.cs` | `9da0659414f125df29c0b27517be0e00120498f226023e74ef1f681bac8de332` | none |
| `Plugins/RynthCore.Plugin.RynthNav/BuildingOutlines.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/BuildingOutlines.cs` | `b655d4522690c92d40e59003d3674716f498ace57871a603ea63c70ddf6b75d4` | none |
| `Plugins/RynthCore.Plugin.RynthNav/NavRegions.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/NavRegions.cs` | `89c43c85db19106be7bc5988a298b4ad9f444484e3b6cd816a502386b798a75f` | none |
| `Plugins/RynthCore.Plugin.RynthNav/NavGraph.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/NavGraph.cs` | `bca5b217684b0b2790e1f0166a17cbf32e506189402f69f9344ef6222e9bb457` | none |
| `Plugins/RynthCore.Plugin.RynthNav/NavCoarse.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/NavCoarse.cs` | `fcde598b2841b062c02e90d38c115371d00f53722d662a823dbc1cba6490019f` | none |
| `Plugins/RynthCore.Plugin.RynthNav/DungeonTileFile.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/DungeonTileFile.cs` | `30d12573decf95b94e235894a86ed185b35b77c76b5c458c1259a8e5858b0713` | none |
| `Plugins/RynthCore.Plugin.RynthNav/TilePathFinder.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/TilePathFinder.cs` | `c5584039f2a5d504666b212eca6760379fc2e05eb180b48561c5546452968ef9` | none |
| `Plugins/RynthCore.Plugin.RynthNav/TripPlan.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/TripPlan.cs` | `843d25ecd30aede5b024231b56dfce2d3e8a396ba0a02a70c4e54b0df001851d` | none |
| `Plugins/RynthCore.Plugin.RynthNav/TripPath.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/TripPath.cs` | `425e607e3d1b7f61d86e895bd2cd8fb516f80bee2188ad8556aaafe2d5ec7ad6` | none |
| `Plugins/RynthCore.Plugin.RynthNav/NavPathQuery.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/NavPathQuery.cs` | `ebbb7e8d66a78533dfcc0c5fd2f3e0ba80d47836b6942e6d05d094ffc1a09ba3` | none |
| `Plugins/RynthCore.Plugin.RynthNav/WalkSteer.cs` | `ThirdParty/RynthNav/Plugins/RynthCore.Plugin.RynthNav/WalkSteer.cs` | `1526e0c8288a8e3da57c5cf5d9c82845e3b4a94717016047427a2764d9c31365` | none |
| `Plugins/Shared/RynthNavPathApi.cs` | `ThirdParty/RynthNav/Plugins/Shared/RynthNavPathApi.cs` | `c7f872607789f6aacbdb028d3a2598da63f0b5fbbb54f6901882a69259dd9d4b` | none |
| `Tools/RynthNav.PortalGraph/PortalRoute.cs` | `ThirdParty/RynthNav/Tools/RynthNav.PortalGraph/PortalRoute.cs` | `c887f988a9e2fe48027d5d5bc476ed9cf2d3c0be51c24796458c798af7a6a424` | none |
| `Shared/RynthCore.TerrainData/DatDatabase.cs` | `ThirdParty/RynthNav/Shared/RynthCore.TerrainData/DatDatabase.cs` | `7555feb5a21d8881935dae90c6cde82938607bc49f56682f385fffdf5470ef7d` | none |
| `Shared/RynthCore.TerrainData/LruCache.cs` | `ThirdParty/RynthNav/Shared/RynthCore.TerrainData/LruCache.cs` | `b9e5b981a1dcd9aaad0690812d93dc15cf070685729db7c84f21f88cf555fde0` | none |
| `Tools/RynthNav.TownNet/CellDat.cs` | `ThirdParty/RynthNav/Tools/RynthNav.TownNet/CellDat.cs` | `01f9e6dd7d3e26b6c31ce8aa14d703c70b2fdefeab4187c830a6deda1de30ebc` | none |
| `Tools/RynthNav.TownNet/Models.cs` | `ThirdParty/RynthNav/Tools/RynthNav.TownNet/Models.cs` | `f002be9f649e9026cb9b850c884e8abcc3d88266884c07d988123ced187c90ac` | none |
| `Tools/RynthNav.TownNet/Geometry.cs` | `ThirdParty/RynthNav/Tools/RynthNav.TownNet/Geometry.cs` | `0663faf25943afb16867fc6c461d2b1137ef20d8e4dfef75ecaaaa17a4db9877` | none |
