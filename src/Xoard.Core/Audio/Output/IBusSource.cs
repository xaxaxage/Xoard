namespace Xoard.Core.Audio.Output;

/// <summary>Живой источник звука для шины (голос, программы): поток рендера шины сам забирает у него блок.</summary>
internal interface IBusSource
{
    /// <summary>Подмешать звук в блок шины (поток рендера; без блокировок и выделений).</summary>
    void MixInto(Span<float> bus);
}
