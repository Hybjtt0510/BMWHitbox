using System;
using System.Collections.Generic;
using System.Reflection;
using GSE.GSUI;
using UnrealEngine.Engine;
using UnrealEngine.UMG;
using UnrealEngine.SlateCore;
using UnrealEngine.Runtime;
using UnrealEngine.Slate;

namespace BMWHitboxUIPrototype
{
    /// <summary>
    /// 在 GSUI 战斗页面的 MainCon 上创建/更新 UMG 线条。
    /// 所有方法都应在游戏线程调用；失败返回 null，不抛异常。
    ///
    /// v1.1 关键变化：**控件池**。
    /// 旧实现每画一条线就 NewObject&lt;UBorder&gt; + AddChildToCanvas，框一多就是
    /// 每帧成百上千次 UMG 创建/销毁；游戏日志里 04:48 / 05:23 / 06:30 / 06:44
    /// 四次“卡死”最后都是 Mono 的
    ///   Ran out of trampolines of type 1 in 'mscorlib.dll' (limit 16384)
    /// （RGCTX 蹦床耗尽，泛型实例化太多）。所以这里改成：
    ///   1) 控件只创建一次，之后只改位置/尺寸/颜色/可见性；
    ///   2) 不用的控件 Collapsed 后放回池子，不再 RemoveFromParent；
    ///   3) 创建数量有硬上限，超了就丢新框而不是把 Mono 撑死。
    /// </summary>
    public static class HitboxWidgetFactory
    {
        private static UWorld _cachedWorld;
        private static UCanvasPanel _cachedCanvas;
        private static UWorld _frameWorld;
        private static APlayerController _framePc;
        private static UCanvasPanel _frameCanvas;
        private static FGeometry _frameGeo;
        private static bool _frameActive;
        private static bool _frameGeoValid;
        private static readonly List<UBorder> _all = new List<UBorder>();
        private static readonly Stack<UBorder> _free = new Stack<UBorder>();
        private static readonly Dictionary<IntPtr, long> _boxGeneration = new Dictionary<IntPtr, long>();
        private static int _created;
        private static FVector2D _canvasOffset;
        private static bool _hasCanvasOffset;
        // 每次发现 HUD 换了新画布就递增。BMWShapeBridge 必须据此丢掉旧世代的 Binding，
        // 否则旧 UBorder 被回收进新池后再复用，却从未 AddChildToCanvas 到新画布（不可见）。
        private static long _generation;
        public static string CalibrationInfo = "";

        /// <summary>控件总数硬上限。超过后不再新建，宁可少画。</summary>
        public static int WidgetLimit = 6000;
        /// <summary>预创建 1500 条线 × 4 层的控件池，覆盖 v1.12.8 的 MAX_BINDINGS，避免黄眉密集预警/下砸时在战斗中临时建 UMG。</summary>
        public const int PrewarmTarget = 6000;

        public static bool SameWorld(UWorld a, UWorld b)
        {
            if (a == null || b == null) return false;
            if (ReferenceEquals(a, b)) return true;
            try { return a.GetAddress() == b.GetAddress(); } catch { return false; }
        }

        public static int CreatedCount { get { return _created; } }
        public static int FreeCount { get { return _free.Count; } }
        public static int LiveCount { get { return _created - _free.Count; } }
        public static long Generation { get { return _generation; } }

        public static bool TryProject(UWorld world, FVector worldPos, out FVector2D screen)
        {
            screen = default(FVector2D);
            if (world == null) return false;
            APlayerController pc = null;
            if (_frameActive && _frameWorld != null && SameWorld(_frameWorld, world)) pc = _framePc;
            if (pc == null) pc = UGameplayStatics.GetPlayerController(world, 0);
            if (pc == null) return false;
            return pc.ProjectWorldLocationToScreen(worldPos, out screen, false);
        }

        public static bool ProjectToCanvas(UWorld world, FVector worldPos, out FVector2D local)
        {
            local = default(FVector2D);
            FVector2D screen;
            if (!TryProject(world, worldPos, out screen)) return false;
            if (_frameActive && _frameGeoValid && _frameWorld != null && SameWorld(_frameWorld, world))
            {
                try
                {
                    local = USlateLibrary.AbsoluteToLocal(_frameGeo, screen);
                    return true;
                }
                catch { }
            }
            UCanvasPanel canvas = GetCanvas(world);
            if (canvas == null) return false;
            local = ToCanvas(canvas, screen);
            return true;
        }

        public static UCanvasPanel GetCanvas(UWorld world)
        {
            if (world == null) return null;
            if (_frameActive && _frameWorld != null && SameWorld(_frameWorld, world) && _frameCanvas != null)
                return _frameCanvas;
            if (_cachedCanvas != null && SameWorld(_cachedWorld, world) && _cachedCanvas.IsValidLowLevel())
                return _cachedCanvas;

            GSUIPage page = GSE.GSUI.GSUI.UIMgr.FindUIPage(world, 2);
            if (page == null) return null;
            FieldInfo f = page.GetType().GetField("MainCon", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f == null) return null;
            UCanvasPanel canvas = f.GetValue(page) as UCanvasPanel;
            if (canvas == null) return null;
            _cachedWorld = world;
            _cachedCanvas = canvas;
            // 画布中心校准：ProjectWorldLocationToScreen 是屏幕坐标，AbsoluteToLocal 用的是
            // 画布几何；如果两者原点/尺寸不一致，所有框会整体平移。用屏幕中心反推偏移。
            _hasCanvasOffset = false;
            try
            {
                APlayerController pc = UGameplayStatics.GetPlayerController(world, 0);
                int vx = 0, vy = 0;
                if (pc != null)
                {
                    pc.GetViewportSize(out vx, out vy);
                    if (vx > 1 && vy > 1)
                    {
                        FGeometry geo = canvas.GetCachedGeometry();
                        FVector2D l0 = USlateLibrary.AbsoluteToLocal(geo, new FVector2D { mX = 0, mY = 0 });
                        _canvasOffset = l0;
                        _hasCanvasOffset = true;
                        CalibrationInfo = "vp=" + vx + "x" + vy +
                            " originLocal=" + (int)l0.mX + "," + (int)l0.mY;
                    }
                }
            }
            catch { }
            // 换画布/换关卡：旧控件全部作废，池子清空（不做 RemoveFromParent，交给 GC）
            _all.Clear();
            _free.Clear();
            _boxGeneration.Clear();
            _created = 0;
            _generation++;
            return canvas;
        }

        /// <summary>
        /// 一帧内缓存 PlayerController / 画布 / 画布几何，避免每条 binding 每条线重复查询。
        /// 只在游戏线程、一次 UpdateBindings 的处理期间有效；不改变世界/画布的合法性判断。
        /// </summary>
        public static bool BeginFrame(UWorld world)
        {
            _frameActive = false;
            _frameGeoValid = false;
            _frameWorld = null;
            _framePc = null;
            _frameCanvas = null;
            if (world == null) return false;
            APlayerController pc = null;
            try { pc = UGameplayStatics.GetPlayerController(world, 0); } catch { }
            UCanvasPanel canvas = GetCanvas(world);
            if (canvas == null) return false;
            _frameWorld = world;
            _framePc = pc;
            _frameCanvas = canvas;
            try
            {
                _frameGeo = canvas.GetCachedGeometry();
                _frameGeoValid = true;
            }
            catch { }
            _frameActive = true;
            return true;
        }

        public static void EndFrame()
        {
            _frameActive = false;
            _frameGeoValid = false;
            _frameWorld = null;
            _framePc = null;
            _frameCanvas = null;
        }

        public static UBorder TryCreateScreenLineColored(UWorld world, float x1, float y1, float x2, float y2, float thickness, FLinearColor color)
        {
            float dx = x2 - x1;
            float dy = y2 - y1;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.5f) return null;

            UCanvasPanel canvas = GetCanvas(world);
            if (canvas == null) return null;

            FVector2D a = ToCanvas(canvas, new FVector2D { mX = x1, mY = y1 });
            FVector2D b = ToCanvas(canvas, new FVector2D { mX = x2, mY = y2 });
            float dx2 = (float)(b.mX - a.mX);
            float dy2 = (float)(b.mY - a.mY);
            float len2 = (float)Math.Sqrt(dx2 * dx2 + dy2 * dy2);
            if (len2 < 0.5f) return null;
            float mx = (float)((a.mX + b.mX) * 0.5);
            float my = (float)((a.mY + b.mY) * 0.5);
            UBorder box = CreateBoxColored(canvas, mx, my, len2, thickness, color);
            if (box == null) return null;

            box.SetRenderTransformPivot(new FVector2D { mX = 0.5f, mY = 0.5f });
            box.SetRenderTransformAngle((float)(Math.Atan2(dy2, dx2) * 180.0 / Math.PI));
            return box;
        }

        public static UBorder CreateBoxColored(UCanvasPanel canvas, float x, float y, float w, float h, FLinearColor color)
        {
            if (canvas == null) return null;

            UBorder box = null;
            while (_free.Count > 0 && box == null)
            {
                UBorder cand = _free.Pop();
                // v0.85：只回收当前画布世代的控件。旧画布世代的控件即使 UObject
                // 还没被回收也绝不能复用，否则 SetVisibility/位置都“写成功”但永远不会显示。
                if (IsCurrentBox(cand)) box = cand;
            }

            if (box == null)
            {
                box = CreateNewPoolBox(canvas);
                if (box == null) return null;
            }

            try
            {
                box.SetVisibility(ESlateVisibility.Visible);
                box.SetBrushColor(color);
                UCanvasPanelSlot slot = box.Slot as UCanvasPanelSlot;
                if (slot != null)
                {
                    slot.SetPosition(new FVector2D { mX = x, mY = y });
                    slot.SetSize(new FVector2D { mX = w, mY = h });
                }
                box.SetRenderTransformPivot(new FVector2D { mX = 0.5f, mY = 0.5f });
                box.SetRenderTransformAngle(0f);
            }
            catch
            {
                return null;
            }
            return box;
        }

        private static UBorder CreateNewPoolBox(UCanvasPanel canvas)
        {
            if (canvas == null) return null;
            if (_created >= WidgetLimit) return null;
            UBorder box = UObject.NewObject<UBorder>(default(ObjectOuter));
            if (box == null) return null;
            UCanvasPanelSlot slot0 = canvas.AddChildToCanvas(box);
            if (slot0 != null)
            {
                slot0.SetAnchors(new FAnchors
                {
                    Minimum = new FVector2D { mX = 0, mY = 0 },
                    Maximum = new FVector2D { mX = 0, mY = 0 }
                });
                slot0.SetAlignment(new FVector2D { mX = 0.5f, mY = 0.5f });
            }
            _all.Add(box);
            try { _boxGeneration[box.GetAddress()] = _generation; } catch { }
            _created++;
            return box;
        }

        /// <summary>控件必须属于当前画布世代；仅 IsValidLowLevel 不代表它挂在当前 HUD 上。</summary>
        private static bool IsCurrentBox(UBorder box)
        {
            if (box == null) return false;
            try
            {
                if (!box.IsValidLowLevel()) return false;
                long gen;
                return _boxGeneration.TryGetValue(box.GetAddress(), out gen) && gen == _generation;
            }
            catch { return false; }
        }

        /// <summary>逐帧预创建隐藏控件放回池子，避免首组警告时在同一帧集中创建。</summary>
        public static int Prewarm(UCanvasPanel canvas, int count)
        {
            if (canvas == null || count <= 0) return 0;
            int made = 0;
            while (made < count && _created < PrewarmTarget && _created < WidgetLimit)
            {
                UBorder box = CreateNewPoolBox(canvas);
                if (box == null) break;
                try { box.SetVisibility(ESlateVisibility.Collapsed); } catch { }
                _free.Push(box);
                made++;
            }
            return made;
        }

        public static UBorder CreateCircleColored(UCanvasPanel canvas, float x, float y, float w, float h, FLinearColor color)
        {
            // 圆环暂时也用矩形池，调用方按需自绘
            return CreateBoxColored(canvas, x, y, w, h, color);
        }

        public static UBorder TryCreateCircleAtWorldLocationColored(UWorld world, FVector worldPos, float w, float h, FLinearColor color)
        {
            FVector2D screen;
            if (!TryProject(world, worldPos, out screen)) return null;
            UCanvasPanel canvas = GetCanvas(world);
            if (canvas == null) return null;
            FVector2D local = ToCanvas(canvas, screen);
            return CreateCircleColored(canvas, (float)local.mX, (float)local.mY, w, h, color);
        }

        public static UBorder TryCreateAtWorldLocationColored(UWorld world, FVector worldPos, float w, float h, FLinearColor color)
        {
            FVector2D screen;
            if (!TryProject(world, worldPos, out screen)) return null;
            UCanvasPanel canvas = GetCanvas(world);
            if (canvas == null) return null;
            FVector2D local = ToCanvas(canvas, screen);
            return CreateBoxColored(canvas, (float)local.mX, (float)local.mY, w, h, color);
        }

        public static void SetBox(UBorder box, float x, float y, float w, float h, FLinearColor color)
        {
            if (box == null) return;
            try
            {
                box.SetVisibility(ESlateVisibility.Visible);
                box.SetBrushColor(color);
                UCanvasPanelSlot slot = box.Slot as UCanvasPanelSlot;
                if (slot != null)
                {
                    slot.SetPosition(new FVector2D { mX = x, mY = y });
                    slot.SetSize(new FVector2D { mX = w, mY = h });
                }
                box.SetRenderTransformPivot(new FVector2D { mX = 0.5f, mY = 0.5f });
                box.SetRenderTransformAngle(0f);
            }
            catch { }
        }

        public static void SetVisible(UBorder box, bool visible)
        {
            if (box == null) return;
            try { box.SetVisibility(visible ? ESlateVisibility.Visible : ESlateVisibility.Collapsed); } catch { }
        }

        /// <summary>回收：Collapsed 放回池子，不做 RemoveFromParent。</summary>
        public static void Destroy(UBorder box)
        {
            if (box == null) return;
            try { if (!box.IsValidLowLevel()) return; } catch { return; }
            try { box.SetVisibility(ESlateVisibility.Collapsed); } catch { }
            // v0.85：换代后旧 Binding 的清理路径可能走到这里；不属于当前画布的控件
            // 不得放回复用池。BMWShapeBridge 在换代时会 ClearBindingsFast 直接丢引用。
            if (IsCurrentBox(box) && _free.Count < WidgetLimit)
                _free.Push(box);
        }

        private static FVector2D ToCanvas(UCanvasPanel canvas, FVector2D screen)
        {
            try
            {
                // 关键：屏幕坐标 -> 画布局部坐标。AbsoluteToLocal 会同时处理
                // 画布原点和缩放（例如 3440 设计宽度缩到 2560 输出）。
                return USlateLibrary.AbsoluteToLocal(canvas.GetCachedGeometry(), screen);
            }
            catch
            {
                return screen;
            }
        }
    }
}
