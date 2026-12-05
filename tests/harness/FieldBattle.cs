// SPDX-License-Identifier: AGPL-3.0-only
using Godot;
using Wol.Engine.Display;
using Wol.Games.Vagrant.Battle;

namespace Wol.Games.Vagrant.Scenes.Field;

/// <summary>
/// Thin Godot HUD bootstrapper over the portable <see cref="FieldBattleController{EventActor}"/>.
/// </summary>
public sealed class FieldBattle : FieldBattleController<EventActor>
{
    public FieldBattle(FieldView view, Node hud) : base(view, BuildHud(view, hud)) { }

    public bool Crowded(EventActor mover, Vector3 next) => Crowded((Wol.Games.Vagrant.Field.IFieldActorBody)mover, new System.Numerics.Vector3(next.X, next.Y, next.Z));
    public void Number(Combatant? target, string text, Vector3 position) => Number(target, text, new System.Numerics.Vector3(position.X, position.Y, position.Z));

    private static BattleHudController? BuildHud(FieldView view, Node hud)
    {
        GodotScreenOverlay? overlay = null;
        BattleHudController? controller = null;
        if (view.Content.Has("hud"))
        {
            try
            {
                overlay = new GodotScreenOverlay { Name = "BattleHud" };
                hud.AddChild(overlay);
                var hudData = view.Content.Field.Data("hud");
                var digits = view.Content.ScreenTexture("hud_digits", true);
                var labels = view.Content.ScreenTexture("hud_labels", true);
                var banner = hudData?.ContainsKey("battle_mode") == true ? view.Content.ScreenTexture("hud_battle_mode") : null;
                var emotes = hudData?.ContainsKey("emotes") == true ? view.Content.ScreenTexture("hud_emotes") : null;
                var pointer = view.Content.ScreenTexture("hud_page_976", true);
                var cue = hudData?.ContainsKey("chain_cue") == true ? view.Content.ScreenTexture("hud_chain_cue") : null;
                var statusPage = view.Content.Has("hud_cursor") ? view.Content.ScreenTexture("hud_cursor", true) : null;
                var noticePage = view.Content.ScreenTexture("hud_page_848", true);
                if (digits != null) overlay.RegisterTexture("digits", digits);
                if (labels != null) overlay.RegisterTexture("labels", labels);
                if (banner != null) overlay.RegisterTexture("banner", banner);
                if (emotes != null) overlay.RegisterTexture("emotes", emotes);
                if (pointer != null) overlay.RegisterTexture("pointer", pointer);
                if (cue != null) overlay.RegisterTexture("cue", cue);
                if (statusPage != null) overlay.RegisterTexture("statuses", statusPage);
                if (noticePage != null) overlay.RegisterTexture("notices", noticePage);
                controller = new BattleHudController(
                    overlay,
                    () =>
                    {
                        var s = overlay.Size.X > 0 && overlay.Size.Y > 0 ? overlay.Size : overlay.GetViewportRect().Size;
                        return new System.Numerics.Vector2(s.X, s.Y);
                    },
                    view.Content.HudLettering,
                    FieldView.GridPixelAspect,
                    banner != null, emotes != null, pointer != null, cue != null, statusPage != null, noticePage != null);
            }
            catch (System.IO.IOException) { overlay?.QueueFree(); overlay = null; controller = null; }
            catch (System.IO.InvalidDataException) { overlay?.QueueFree(); overlay = null; controller = null; }
        }
        var status = new Label { Position = new Vector2(16, controller != null ? 150 : 12), Name = "Status" };
        status.AddThemeColorOverride("font_outline_color", Colors.Black);
        status.AddThemeConstantOverride("outline_size", 4);
        hud.AddChild(status);
        view.AttachBattleHud(overlay, status);
        return controller;
    }
}
