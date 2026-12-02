using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility
{
    [StaticConstructorOnStartup]
    internal static class GlassMaterials
    {
        private const int DeckBackingQueue = 1900;
        internal static readonly Material Deck;
        internal static readonly Material Skylight;

        static GlassMaterials()
        {
            Deck = MaterialPool.MatFrom("AASBExt/GlassDeck", ShaderDatabase.Transparent, 3000);
            Skylight = MaterialPool.MatFrom("AASBExt/GlassSkylight", ShaderDatabase.Transparent, 3000);
            LongEventHandler.ExecuteWhenFinished(PrepareDeckBacking);
        }

        private static void PrepareDeckBacking()
        {
            var terrain = DefDatabase<TerrainDef>.GetNamedSilentFail("AASBExt_ExperimentalGlassFloor");
            if (terrain?.graphic is not Graphic_Terrain graphic)
                return;

            // The opaque backing is below the lower-floor projection. Keep the
            // Def's precedence for terrain edges, and keep the original pooled
            // material intact. The new graphic is owned by GraphicDatabase.
            terrain.graphic = GraphicDatabase.Get<Graphic_Terrain>(graphic.path, graphic.Shader,
                graphic.drawSize, graphic.color, DeckBackingQueue);
        }
    }
}
