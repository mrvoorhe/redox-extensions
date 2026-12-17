using System.Collections.Generic;
using System.Globalization;

namespace RedoxExtensions.WorldRecording;

/// <summary>Names of the creature type enum (Decal <c>LongValueKey.Species</c>), as ACE's <c>CreatureType</c>.</summary>
public static class CreatureSpecies
{
    private static readonly string[] Names =
    {
        null, "Olthoi", "Banderling", "Drudge", "Mosswart", "Lugian", "Tumerok", "Mite", "Tusker", "Phyntos Wasp",
        "Rat", "Auroch", "Cow", "Golem", "Undead", "Gromnie", "Reedshark", "Armoredillo", "Fae", "Virindi",
        "Wisp", "Knathtead", "Shadow", "Mattekar", "Mumiyah", "Rabbit", "Sclavus", "Shallows Shark", "Monouga", "Zefir",
        "Skeleton", "Human", "Shreth", "Chittick", "Moarsman", "Olthoi Larvae", "Slithis", "Deru", "Fire Elemental", "Snowman",
        "Unknown", "Bunny", "Lightning Elemental", "Rockslide", "Grievver", "Niffis", "Ursuin", "Crystal", "Hollow Minion", "Scarecrow",
        "Idol", "Empyrean", "Hopeslayer", "Doll", "Marionette", "Carenzi", "Siraluun", "Aun Tumerok", "Hea Tumerok", "Simulacrum",
        "Acid Elemental", "Frost Elemental", "Elemental", "Statue", "Wall", "Altered Human", "Device", "Harbinger", "Dark Sarcophagus", "Chicken",
        "Gotrok Lugian", "Margul", "Bleached Rabbit", "Nasty Rabbit", "Grimacing Rabbit", "Burun", "Target", "Ghost", "Fiun", "Eater",
        "Penguin", "Ruschk", "Thrungus", "Viamontian Knight", "Remoran", "Swarm", "Moar", "Enchanted Arms", "Sleech", "Mukkir",
        "Merwart", "Food", "Paradox Olthoi", "Harvest", "Energy", "Apparition", "Aerbax", "Touched", "Blighted Moarsman", "Gear Knight",
        "Gurog", "Anekshay",
    };

    /// <summary>The name of a species number; <c>Species &lt;n&gt;</c> for one this table doesn't know, null for 0
    /// or less (unknown).</summary>
    public static string Name(int species)
    {
        if (species <= 0)
            return null;
        return species < Names.Length ? Names[species] : "Species " + species.ToString(CultureInfo.InvariantCulture);
    }

    public static IList<string> All => Names;
}
