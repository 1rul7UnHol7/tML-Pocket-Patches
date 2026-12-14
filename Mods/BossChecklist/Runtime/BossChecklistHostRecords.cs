using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Hosting;

internal static class BossChecklistHostRecords
{
    internal static Action Open()
    {
        if (!ModLoader.TryGetMod("BossChecklist", out Mod mod))
            return null;

        try
        {
            if (!mod.TryFind<ModPlayer>("RecordModPlayer", out ModPlayer recordTemplate))
                return null;
            ModPlayer records = Main.LocalPlayer.GetModPlayer(recordTemplate);
            const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags anyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            object tracker = mod.Code.GetType("BossChecklist.BossChecklist", false)
                ?.GetField("bossTracker", anyStatic)?.GetValue(null);
            if (tracker?.GetType().GetField("BossRecordKeys", anyInstance)?.GetValue(tracker) is not List<string> keys)
                return null;
            FieldInfo field = mod.Code.GetType("BossChecklist.Systems.RecordSystem", false)
                ?.GetField("ServerRecordCollection", anyStatic);
            if (field == null || !field.FieldType.IsArray)
                return null;
            return Open(field, records, keys, Main.myPlayer);
        }
        catch (Exception ex)
        {
            Patcher.Log($"BossChecklist host records skipped (v{mod.Version}): {ex.Message}");
            return null;
        }
    }

    private static Action Open(FieldInfo field, ModPlayer player, List<string> keys, int hostSlot)
    {
        // The world already loaded in singleplayer. Replaying OnWorldLoad would clear its records.
        var hostRecords = player.GetType().GetProperty("RecordsForWorld", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(player) as IList;
        if (hostRecords == null)
        {
            Patcher.Log("BossChecklist host world records not loaded yet; skipping server record mirror.");
            return null;
        }

        Type listType = field.FieldType.GetElementType();
        if (listType == null || !listType.IsGenericType)
            return null;
        ConstructorInfo newRecord = listType.GetGenericArguments()[0].GetConstructor(new[] { typeof(string) });
        if (newRecord == null)
            return null;
        Array slots = Array.CreateInstance(listType, Main.maxPlayers);
        for (int slot = 0; slot < slots.Length; slot++)
        {
            if (slot == hostSlot)
            {
                // The local player receives no network copy of their personal bests.
                slots.SetValue(hostRecords, slot);
                continue;
            }
            var records = (IList)Activator.CreateInstance(listType);
            foreach (string key in keys)
                records.Add(newRecord.Invoke(new object[] { key }));
            slots.SetValue(records, slot);
        }

        object previous = field.GetValue(null);
        field.SetValue(null, slots);
        return () => field.SetValue(null, previous);
    }
}
