/* eslint max-params: 0 */
import { connect } from 'react-redux';
import { createSelector } from 'reselect';
import createArtistSelector from 'Store/Selectors/createArtistSelector';
import createQueueItemSelector from 'Store/Selectors/createQueueItemSelector';
import createTrackFileSelector from 'Store/Selectors/createTrackFileSelector';
import AlbumRow from './AlbumRow';

function createMapStateToProps() {
  const selectQueueItem = createQueueItemSelector();

  return createSelector(
    createArtistSelector(),
    createTrackFileSelector(),
    (state, { id }) => selectQueueItem(state, { albumId: id }),
    (artist = {}, trackFile, queueItem) => {
      return {
        foreignArtistId: artist.foreignArtistId,
        artistMonitored: artist.monitored,
        trackFilePath: trackFile ? trackFile.path : null,
        isQueued: !!queueItem
      };
    }
  );
}
export default connect(createMapStateToProps)(AlbumRow);
