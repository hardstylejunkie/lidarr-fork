import ModelBase from 'App/ModelBase';
import Artist from 'Artist/Artist';
import { QualityModel } from 'Quality/Quality';
import CustomFormat from 'typings/CustomFormat';

export interface Statistics {
  trackCount: number;
  trackFileCount: number;
  percentOfTracks: number;
  sizeOnDisk: number;
  totalTrackCount: number;
}

interface Album extends ModelBase {
  artistId: number;
  artist: Artist;
  foreignAlbumId: string;
  title: string;
  overview: string;
  disambiguation?: string;
  albumType: string;
  monitored: boolean;
  releaseDate: string;
  statistics: Statistics;
  lastSearchTime?: string;
  isSaving?: boolean;
  quality?: QualityModel;
  qualityWeight?: number;
  qualityCutoffNotMet?: boolean;
  releaseGroup?: string;
  customFormats?: CustomFormat[];
  customFormatScore?: number;
}

export default Album;
