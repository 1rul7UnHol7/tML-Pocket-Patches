using System.Collections.Generic;
using Terraria.UI;

namespace MobileJoystick;

public partial class MobileInventorySystem
{
    private static bool IsFargoInventoryPanel(GameInterfaceLayer layer) =>
        layer.Name is "Fargos: Difficulty Selection Menu" or "Fargos: Soul Toggler" or "Fargos: Active Skill Menu"
            or "Fargos: Combined UI" or "Fargos: StatSheetUI" or "Fargos: PotionBagUI";

    private static bool IsFargoInventoryButton(GameInterfaceLayer layer) =>
        layer.Name is "Fargos: Soul Toggler Toggler" or "Fargos: Combined UI Button" or "Fargos: Oncoming Mutant Manager";
}
